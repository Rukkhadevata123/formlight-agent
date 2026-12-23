using System.Collections.Immutable;
using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting.Git;

internal sealed record GitReview(ReviewScope Scope, TurnAttachment.Source Evidence)
{
    private sealed record Range(string Base, string Tip, bool Root = false)
    {
        internal string[] Revisions => Root ? [Tip] : [Base, Tip];
    }

    internal static async Task<GitReview> PrepareAsync(IWorkspaceSession session, ReviewTarget target,
        OutputRedactor redact, int inputLimit, CancellationToken token)
    {
        if (session.LocalWorkspace is not { } workspace || session.Target.RepositoryId is null)
            throw new InvalidDataException("审查需要本机 Git 工作区，请选择仓库根目录。");
        var git = new LocalGit(workspace);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            return await CollectAsync(git, session, target, redact, inputLimit, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidDataException("读取 Git 差异超时，未发送模型请求。");
        }
        catch (WorkspaceException)
        {
            throw new InvalidDataException("无法读取 Git 差异，请检查提交、分支和共同祖先。");
        }
    }

    private static async Task<GitReview> CollectAsync(LocalGit git, IWorkspaceSession session, ReviewTarget target,
        OutputRedactor redact, int inputLimit, CancellationToken token)
    {
        var comparison = await ResolveAsync(git, target, token);
        var snapshot = comparison is null ? await git.SnapshotAsync(token) : await CommittedAsync(git, comparison, token);
        var baseline = comparison?.Base ?? snapshot.Head;
        var tip = comparison?.Tip ?? "暂存区与工作区";
        if (snapshot.Files.Count == 0 && !snapshot.Partial)
            throw new InvalidDataException($"所选范围没有差异（{baseline} → {tip}），未发送模型请求。");

        var remaining = Math.Min(inputLimit / 3, 64_000);
        var included = ImmutableArray.CreateBuilder<string>();
        var omitted = ImmutableArray.CreateBuilder<string>();
        if (snapshot.Partial)
            omitted.Add("另有受保护、冲突、子模块或超出列表上限的路径");
        var body = new StringBuilder();
        foreach (var entry in snapshot.Files.Values)
        {
            var path = redact.Text(entry.Path);
            if (included.Count >= 64 || remaining < 64)
            {
                omitted.Add(path + " · 容量限制");
                continue;
            }
            var diff = await EvidenceAsync(git, session, comparison, entry, path, omitted, token);
            if (diff.Length == 0)
                continue;
            var block = redact.Text($"\nFile: {entry.Path} ({entry.Status})\n{diff}");
            var used = InputTokenEstimate.CountText(block, remaining, token);
            if (used > remaining || body.Length + block.Length > 256 * 1024)
            {
                omitted.Add(path + " · 输入预算");
                continue;
            }
            body.Append(block);
            remaining -= used;
            included.Add(path);
        }
        if (comparison is null && snapshot.Compare(await git.SnapshotAsync(token)) == GitStability.Changed)
            throw new InvalidDataException("收集差异期间工作区有变化，请重新发送审查。");
        if (included.Count == 0)
            throw new InvalidDataException($"没有可提交审查的文本差异，未发送请求。{string.Join("、", omitted.Take(3))}");
        var scope = new ReviewScope(target, baseline, tip, included.ToImmutable(), omitted.ToImmutable());
        var intro = $"{scope.Description}\n{scope.Included.Length} file(s). {scope.Omitted.Length} omissions. " +
            "Use only the listed File paths for findings. Staged and unstaged represent consecutive layers.\n";
        return new(scope, new("Git · " + scope.Description, intro + body));
    }

    private static async Task<string> EvidenceAsync(LocalGit git, IWorkspaceSession session, Range? comparison,
        GitEntry entry, string path, ImmutableArray<string>.Builder omitted, CancellationToken token)
    {
        var text = new StringBuilder();
        if (comparison is not null)
        {
            Append(await git.DiffAsync(comparison.Revisions, [entry], token, comparison.Root), "");
            return text.ToString();
        }

        if (entry.HasStagedDiff)
            Append(await git.DiffAsync(["--cached"], [entry], token), "Staged (HEAD to index)");
        if (entry.Working is null)
        {
            omitted.Add(path + " · 无法核验工作区文件，已省略工作区内容");
        }
        else if (entry.Status[1] == '?')
        {
            var read = await session.ReadFileAsync(entry.Path, cancellationToken: token);
            if (read is { Status: ToolStatus.Completed, Data: { } file })
                Append(new(file.Truncated ? file.Content + "\n… truncated" : file.Content, file.Truncated), "Untracked, from line 1:");
            else
                omitted.Add(path + " · 无法读取未跟踪文本");
        }
        else if (entry.HasWorkingDiff)
        {
            Append(await git.DiffAsync([], [entry], token), "Unstaged (index to worktree)");
        }
        return text.ToString();

        void Append(GitDiff diff, string label)
        {
            var value = diff.Text;
            if (diff.Restricted)
            {
                omitted.Add(path + " · Git 差异路径无法核实");
                return;
            }
            if (string.IsNullOrWhiteSpace(value) || value.Contains('\0') || value.Contains('\uFFFD') ||
                value.StartsWith("Binary files ", StringComparison.Ordinal) || value.Contains("\nBinary files ", StringComparison.Ordinal))
            {
                omitted.Add(path + " · 无可用文本差异");
                return;
            }
            if (label.Length > 0)
                text.Append(label).Append('\n');
            text.Append(value).Append('\n');
            if (diff.Truncated)
                omitted.Add(path + " · 差异仅提供前段");
        }
    }

    private static async Task<Range?> ResolveAsync(LocalGit git, ReviewTarget target, CancellationToken token)
    {
        if (target.Commit is { } id)
        {
            if (target.Branch is not null || id != "HEAD" && (id.Length is < 4 or > 64 || !id.All(char.IsAsciiHexDigit)))
                throw new InvalidDataException("请输入提交哈希或 HEAD。");
            var commit = await git.RunAsync(token, "rev-parse", "--verify", "--end-of-options", id + "^{commit}");
            // A shallow boundary still has a parent in the commit header. Never present it as a root.
            var header = await git.RunAsync(token, "cat-file", "commit", commit);
            var second = header.Split('\n', 3).ElementAtOrDefault(1) ??
                throw new InvalidDataException("无法确认提交信息。");
            if (!second.StartsWith("parent ", StringComparison.Ordinal))
                return new("空树", commit, true);
            var parent = second[7..];
            return parent.Length == commit.Length && parent.All(char.IsAsciiHexDigit)
                ? new(parent, commit) : throw new InvalidDataException("无法确认父提交。");
        }
        if (target.Branch is not { } branch)
            return null;
        if (string.IsNullOrWhiteSpace(branch) || branch.Length > 256 || branch.StartsWith('-') || branch.Any(char.IsControl))
            throw new InvalidDataException("请输入基准分支名。");
        var name = "refs/heads/" + branch;
        await git.RunAsync(token, "check-ref-format", name);
        string from;
        try { from = await git.RunAsync(token, "show-ref", "--hash", "--verify", name); }
        catch (WorkspaceException)
        {
            from = await git.RunAsync(token, "show-ref", "--hash", "--verify", "refs/remotes/" + branch);
        }
        var head = await git.RunAsync(token, "rev-parse", "--verify", "HEAD");
        return new(await git.RunAsync(token, "merge-base", from, head), head);
    }

    private static async Task<GitSnapshot> CommittedAsync(LocalGit git, Range range, CancellationToken token)
    {
        var output = await git.RunAsync(token, [.. LocalGit.DiffCommand(range.Root), "--no-ext-diff", "--no-textconv",
            "--name-status", "-z", "--find-renames", .. range.Revisions, "--"]);
        var parts = output.Split('\0');
        Dictionary<string, GitEntry> files = [];
        var partial = LocalGit.Truncated(output);
        for (var i = 0; i + 1 < parts.Length - 1; i++)
        {
            var status = parts[i];
            var previous = status.StartsWith('R') ? parts[++i] : null;
            if (i + 1 >= parts.Length - 1 || files.Count >= 128)
            {
                partial = true;
                break;
            }
            var path = parts[++i];
            if (!git.Eligible(path) || previous is not null && !git.Eligible(previous))
            {
                partial = true;
                continue;
            }
            files[path] = new(path, previous, status, "", "");
        }
        return new(range.Tip, files, partial);
    }
}
