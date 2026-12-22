using Formlight.Agent.Core;
using Formlight.Execution;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;

namespace Formlight.Agent.Tools.Local;

internal sealed class LocalWorkspaceSession(ExecutionRuntime.ExecutionSession session, WorkspaceBinding target)
    : IWorkspaceSession
{
    private readonly Lazy<Task> _close = new(session.CloseAsync);

    public WorkspaceBinding Target => target;

    public Task<WorkspaceResult<ReadResult>> ReadFileAsync(string path, int startLine = 1, int? endLine = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => session.ReadFile(path, startLine, endLine, cancellationToken),
            static read => read.File, cancellationToken);
    }

    public Task<WorkspaceResult<BashResult>> BashAsync(string command, string workdir = ".", int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => session.Bash(command, workdir, timeoutSeconds, cancellationToken),
            static output => output, cancellationToken);
    }

    public Task<WorkspaceResult<PatchApplyResult>> ApplyPatchAsync(string patch, bool dryRun,
        CancellationToken cancellationToken = default, string? expectedRevision = null)
    {
        return ExecuteAsync(() => session.ApplyPatch(patch, dryRun, cancellationToken, expectedRevision),
            static output => output, cancellationToken);
    }

    private async Task<WorkspaceResult<T>> ExecuteAsync<TValue, T>(Func<ExecutionCall<TValue>> start,
        Func<TValue, T> project, CancellationToken token) where TValue : class where T : class
    {
        ObjectDisposedException.ThrowIf(_close.IsValueCreated, this);
        token.ThrowIfCancellationRequested();
        var call = start();
        // A cancellation during installation can still produce a verified commit. Always drain the original call.
        var result = await call.Completion;
        if (token.IsCancellationRequested)
            await _close.Value.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        return WorkspaceResult<T>.FromExecution(call.Key.CallId, result.Outcome, result.Cleanup.ToString(),
            result.Value is null ? null : project(result.Value), result.Error, result.Patch);
    }

    public ValueTask DisposeAsync()
    {
        return new(_close.Value);
    }
}
