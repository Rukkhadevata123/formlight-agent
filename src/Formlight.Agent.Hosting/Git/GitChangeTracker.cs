using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;

namespace Formlight.Agent.Hosting.Git;

// A failure to observe Git must not fail a tool call or change the turn's termination reason.
internal sealed class GitChangeTracker(LocalGit? git, IWorkspaceSession session, OutputRedactor redact)
{
    private GitSnapshot? _start;

    internal async Task StartAsync(CancellationToken token)
    {
        if (git is null)
            return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try { _start = await git.SnapshotAsync(deadline.Token); }
        catch (Exception error) when (LocalGit.Unavailable(error) || error is OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
    }

    internal async Task<GitChanges> FinishAsync(TurnResult result, CancellationToken cancellationToken)
    {
        if (git is null)
            return Missing(session.LocalWorkspace is null ? "远程会话不读取本机 Git。" : "当前目录没有 Git 工作区。");
        if (_start is null)
            return Missing("未取得轮初快照，无法比较。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        try
        {
            var end = await git.SnapshotAsync(token);
            var partial = _start.Partial || end.Partial;
            var moved = _start.Head != end.Head;
            var staged = await PreviewAsync(end, staged: true, token);
            var working = await PreviewAsync(end, staged: false, token);
            var verified = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var receipt in result.Steps.SelectMany(s => s.Exchanges)
                .Select(e => e.Result.Observation).OfType<ToolObservation.Patch>())
            {
                if (receipt.VerifiedChange is not { } id)
                    continue;
                foreach (var path in await session.VerifiedPathsAsync(id, token))
                    verified[path] = id;
            }
            var stability = end.Files.Count > 0 || verified.Count > 0
                ? end.Compare(await git.SnapshotAsync(token)) : GitStability.Stable;
            var unstable = stability == GitStability.Changed;
            var files = new List<GitFileChange>();
            foreach (var path in _start.Files.Keys.Union(end.Files.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var before = _start.Files.GetValueOrDefault(path);
                var after = end.Files.GetValueOrDefault(path);
                var previous = after?.Previous ?? before?.Previous;
                var unknown = moved || unstable || before is { Working: null } || after is { Working: null } ||
                    _start.Partial && before is null || end.Partial && after is null;
                var proof = !unstable && !moved && after is { Working: not null } &&
                    verified.TryGetValue(path, out var id) ? id : (Guid?)null;
                files.Add(new(redact.Text(path), previous is null ? null : redact.Text(previous),
                    before?.Status, after?.Status, unknown ? null : before != after, proof));
            }
            List<string> warnings = [];
            if (unstable)
                warnings.Add("采样时工作区再次变化，请重新核对。");
            if (moved)
                warnings.Add("HEAD 已变化，前后基准不同。");
            if (partial)
                warnings.Add("部分路径未列出，可能涉及冲突、子模块、私有路径或数量上限。");
            if (!unstable && staged.Truncated)
                warnings.Add("暂存区差异过长，仅显示前段。");
            if (!unstable && working.Truncated)
                warnings.Add("工作区差异过长，仅显示前段。");
            if (staged.Restricted || working.Restricted)
                warnings.Add("已省略无法核实路径的 Git 差异。");
            if (stability == GitStability.Unverified)
                warnings.Add("部分文件过大或无法读取，已省略对应的工作区内容。");
            return new(_start.Head, end.Head, [.. files], unstable ? "" : redact.Text(staged.Text),
                unstable ? "" : redact.Text(working.Text), warnings.Count == 0 ? null : string.Concat(warnings));
        }
        catch (Exception error) when (LocalGit.Unavailable(error) || error is OperationCanceledException)
        {
            return Missing("未能核实轮末状态，请在本机检查 Git 差异。");
        }
    }

    private GitChanges Missing(string note)
    {
        return new(_start?.Head, null, [], "", "", note);
    }

    // Only tracked differences are retained automatically. Do not archive arbitrary untracked file contents.
    private async Task<GitDiff> PreviewAsync(GitSnapshot snapshot, bool staged, CancellationToken token)
    {
        var entries = snapshot.Files.Values.Where(e => staged ? e.HasStagedDiff : e.HasWorkingDiff).ToArray();
        return entries.Length == 0 ? new() : await git!.DiffAsync(staged ? ["--cached"] : [], entries, token);
    }
}
