using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;

namespace Formlight.Agent.Hosting.Git;

// A failure to observe Git must not fail a tool call or change the turn's termination reason.
internal sealed class GitChangeTracker(IWorkspaceSession session, OutputRedactor redact)
{
    private readonly LocalGit? _git = session.LocalWorkspace is { } directory && session.Target.RepositoryId is not null
        ? new(directory) : null;
    private GitSnapshot? _start;

    internal async Task StartAsync(CancellationToken token)
    {
        if (_git is null)
            return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try { _start = await _git.SnapshotAsync(deadline.Token); }
        catch (Exception error) when (LocalGit.Unavailable(error) || error is OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
    }

    internal async Task<GitChanges> FinishAsync(TurnResult result)
    {
        if (_git is null)
            return Missing(session.LocalWorkspace is null ? "远程会话不读取本机 Git。" : "当前目录没有 Git 工作区。");
        if (_start is null)
            return Missing("未取得轮初快照，无法比较。");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        try
        {
            var end = await _git.SnapshotAsync(token);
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
            var unstable = (end.Files.Count > 0 || verified.Count > 0) && !end.Matches(await _git.SnapshotAsync(token));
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
            var warning = unstable ? "采样时工作区再次变化，请重新核对。" :
                moved ? "HEAD 已变化，前后基准不同。" :
                partial ? "部分路径未列出，可能涉及冲突、子模块、私有路径或数量上限。" : null;
            return new(_start.Head, end.Head, [.. files], unstable ? "" : staged, unstable ? "" : working, warning);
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
    private async Task<string> PreviewAsync(GitSnapshot snapshot, bool staged, CancellationToken token)
    {
        var paths = snapshot.Files.Values.Where(e => e.Status[staged ? 0 : 1] is not ('.' or '?'))
            .SelectMany(e => e.Paths).ToArray();
        return paths.Length == 0 ? "" : redact.Text(await _git!.DiffAsync(staged ? ["--cached"] : [], paths, token));
    }
}
