using System.Security.Cryptography;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting.Git;

internal sealed record GitEntry(string Path, string? Previous, string Status, string Index, string? Working)
{
    internal IEnumerable<string> Paths => Previous is null ? [Path] : [Previous, Path];
    internal bool HasStagedDiff => Status is [not ('.' or '?'), _];
    internal bool HasWorkingDiff => Status is [_, not ('.' or '?')] && Working is not null;
}

internal sealed record GitDiff(string Text = "", bool Truncated = false, bool Restricted = false);

internal enum GitStability { Stable, Unverified, Changed }

internal sealed record GitSnapshot(string Head, Dictionary<string, GitEntry> Files, bool Partial)
{
    internal GitStability Compare(GitSnapshot other)
    {
        var changed = Head != other.Head || Partial != other.Partial || Files.Count != other.Files.Count ||
            Files.Any(f => other.Files.GetValueOrDefault(f.Key) != f.Value);
        return changed ? GitStability.Changed :
            Files.Values.Any(f => f.Working is null) ? GitStability.Unverified : GitStability.Stable;
    }
}

/// <summary>Read one bounded Git report against the selected checkout.</summary>
public delegate Task<string> GitReport(string root, CancellationToken token, params string[] arguments);

// Keep Git plumbing local. No checkout, index refresh, shell, external diff or textconv.
internal sealed class LocalGit(ProjectWorkspace workspace, GitReport read)
{
    internal async Task<string> RunAsync(CancellationToken token, params string[] args)
    {
        workspace.VerifyIdentity();
        if (!Path.Exists(Path.Combine(workspace.Root, ".git")))
            throw new InvalidDataException("当前目录不是 Git 工作区根目录。");
        var output = await read(workspace.Root, token,
            ["--literal-pathspecs", "--no-lazy-fetch", "-c", "core.fsmonitor=false", "-c", "core.quotePath=false", .. args]);
        workspace.VerifyIdentity();
        return output;
    }

    // Execution drains the pipe and retains the first 16,000 characters. Never parse a partial -z field.
    internal static bool Truncated(string value)
    {
        return value.Length > 16_000;
    }

    internal async Task<GitSnapshot> SnapshotAsync(CancellationToken token)
    {
        var report = await RunAsync(token, "status", "--porcelain=v2", "-z", "--branch", "--no-ahead-behind",
            "--untracked-files=all", "--renames", "--ignore-submodules=none");
        var fields = report.Split('\0');
        const string prefix = "# branch.oid ";
        if (!fields[0].StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("无法确认 Git 工作区基准。");
        var head = fields[0][prefix.Length..];
        Dictionary<string, GitEntry> files = [];
        var partial = Truncated(report);
        for (var i = 1; i < fields.Length - 1; i++)
        {
            var item = fields[i];
            if (item.StartsWith('#'))
                continue;
            // Porcelain v2 has fixed metadata fields, followed by the literal filename (possibly containing spaces).
            var count = item[0] switch { '1' => 9, '2' => 10, 'u' => 11, '?' => 2, _ => 0 };
            if (count == 0 || item[0] == '2' && i + 1 >= fields.Length - 1)
            {
                partial = true;
                break;
            }
            var parts = item.Split(' ', count);
            var path = parts[^1];
            var previous = item[0] == '2' ? fields[++i] : null;
            var xy = item[0] == '?' ? "??" : parts[1];
            if ((files.Count >= 128 && !files.ContainsKey(path)) || !Eligible(path) || previous is not null && !Eligible(previous) ||
                item[0] is 'u' || item[0] != '?' && parts[2][0] == 'S')
            {
                partial = true;
                continue;
            }
            var stamp = xy[1] is '.' or 'D' ? "" : await FingerprintAsync(path, token);
            var entry = new GitEntry(path, previous, xy, item[..^path.Length], stamp);
            // Removing a file from the index can leave an untracked file at the same path.
            if (files.TryGetValue(path, out var other))
            {
                var (tracked, untracked) = xy == "??" ? (other, entry) : (entry, other);
                entry = tracked with { Status = tracked.Status[0] + "?", Working = untracked.Working };
            }
            files[path] = entry;
        }
        return new(head, files, partial);
    }

    // Match Execution's private names and links even for paths deleted from the working tree.
    internal bool Eligible(string path)
    {
        if (!WorkspaceText.ValidPath(path) || path.Any(char.IsControl) || path.Contains('\uFFFD') ||
            path.Split('/').Any(p => p is ".." or "." or "" || p.EndsWith('.') || p.EndsWith(' ') ||
                Path.GetExtension(p).ToLowerInvariant() is ".pfx" or ".p12" or ".key" or ".pem"))
        {
            return false;
        }
        try
        {
            var full = Path.GetFullPath(path, workspace.Root);
            ProjectWorkspace.ValidateRootPath(full);
            // A pathspec that names a directory could also match private descendants.
            return !Directory.Exists(full);
        }
        catch (Exception error) when (Unavailable(error))
        {
            return false;
        }
    }

    private async Task<string?> FingerprintAsync(string path, CancellationToken token)
    {
        try
        {
            await using var file = ReadOnlyFile.OpenRead(Path.Combine(workspace.Root, path));
            return file.Length > 256 * 1024 ? null : Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        }
        catch (Exception error) when (Unavailable(error))
        {
            return null;
        }
    }

    // A literal path can still select a directory in the other tree. Check both names of every
    // change from the same Git invocation before exposing any patch text, including in the panel.
    internal async Task<GitDiff> DiffAsync(string[] range, GitEntry[] entries, CancellationToken token, bool root = false)
    {
        for (var attempt = 0; entries.Length > 0 && attempt < 2; attempt++)
        {
            var paths = entries.SelectMany(e => e.Paths).ToHashSet(StringComparer.Ordinal);
            var report = await RunAsync(token, [.. DiffCommand(root), "--no-ext-diff", "--no-textconv", "--no-color",
                "--no-relative", "--find-renames", "--raw", "-z", "--patch", "--unified=3", .. range, "--", .. paths]);
            var split = report.IndexOf("\0\0", StringComparison.Ordinal);
            if (split < 0)
                break;
            var excluded = ExcludedPaths(report[..split], paths);
            if (excluded is null)
                break;
            if (excluded.Count == 0)
                return new(report[(split + 2)..], Truncated(report), Restricted: attempt > 0);

            // The panel batches a whole layer. Retry once without the offending pathspecs.
            entries = [.. entries.Where(e => !e.Paths.Any(excluded.Contains))];
        }
        return new(Restricted: true);
    }

    private HashSet<string>? ExcludedPaths(string raw, HashSet<string> requested)
    {
        HashSet<string> excluded = [];
        var fields = raw.Split('\0');
        for (var i = 0; i < fields.Length;)
        {
            // --raw -z: :oldmode newmode oldid newid status NUL path [NUL destination]
            var header = fields[i++].Split(' ');
            if (header is not [":000000" or ":100644" or ":100755", "000000" or "100644" or "100755", _, _, { Length: > 0 } status])
                return null;
            var count = status[0] switch { 'R' or 'C' => 2, 'A' or 'M' or 'D' => 1, _ => 0 };
            if (count == 0 || i + count > fields.Length)
                return null;
            for (var end = i + count; i < end; i++)
            {
                var actual = fields[i];
                if (requested.Contains(actual) && Eligible(actual))
                    continue;
                var matched = false;
                foreach (var path in requested)
                {
                    if (actual.StartsWith(path, StringComparison.Ordinal) && (actual.Length == path.Length || actual[path.Length] == '/'))
                    {
                        excluded.Add(path);
                        matched = true;
                    }
                }
                if (!matched)
                    return null;
            }
        }
        return excluded;
    }

    internal static string[] DiffCommand(bool root)
    {
        return root ? ["diff-tree", "--root", "-r", "--no-commit-id"] : ["diff"];
    }

    internal static bool Unavailable(Exception error)
    {
        return error is WorkspaceException or InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or System.Text.Json.JsonException;
    }
}
