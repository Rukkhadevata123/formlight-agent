using System.Security.Cryptography;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting.Git;

internal sealed record GitEntry(string Path, string? Previous, string Status, string Index, string? Working)
{
    internal IEnumerable<string> Paths => Previous is null ? [Path] : [Previous, Path];
}

internal sealed record GitSnapshot(string Head, Dictionary<string, GitEntry> Files, bool Partial)
{
    internal bool Matches(GitSnapshot other)
    {
        return Head == other.Head && Partial == other.Partial && Files.Count == other.Files.Count &&
            Files.All(f => other.Files.GetValueOrDefault(f.Key) == f.Value);
    }
}

// Keep Git plumbing local. No checkout, index refresh, shell, external diff or textconv.
internal sealed class LocalGit(ProjectWorkspace workspace)
{
    internal async Task<string> RunAsync(CancellationToken token, params string[] args)
    {
        workspace.VerifyIdentity();
        if (!Path.Exists(Path.Combine(workspace.Root, ".git")))
            throw new InvalidDataException("当前目录不是 Git 工作区根目录。");
        var output = await GitWorktree.ReportAsync(workspace.Root, token,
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
            if (files.Count >= 128)
            {
                partial = true;
                break;
            }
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
            if (!Eligible(path) || previous is not null && !Eligible(previous) ||
                item[0] is 'u' || item[0] != '?' && parts[2][0] == 'S')
            {
                partial = true;
                continue;
            }
            var stamp = xy[1] is '.' or 'D' ? "" : await FingerprintAsync(path, token);
            files[path] = new(path, previous, xy, item[..^path.Length], stamp);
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

    internal Task<string> DiffAsync(string[] range, IEnumerable<string> paths, CancellationToken token, bool root = false)
    {
        return RunAsync(token, [.. DiffCommand(root), "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative",
            "--find-renames", "--unified=3", .. range, "--", .. paths]);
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
