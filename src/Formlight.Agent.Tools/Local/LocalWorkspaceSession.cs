using System.Text;
using Formlight.Agent.Core;
using Formlight.Execution;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;
using Formlight.Execution.Recovery;

namespace Formlight.Agent.Tools.Local;

internal sealed class LocalWorkspaceSession(ExecutionRuntime.ExecutionSession session, WorkspaceBinding target, ProjectWorkspace workspace,
    LocalRecoverySession recovery) : IWorkspaceSession
{
    private readonly Lazy<Task> _close = new(session.CloseAsync);
    private readonly Lock _captureBudget = new();
    private int _extraCharacters = 512 * 1024;

    public WorkspaceBinding Target => target;
    public ProjectWorkspace LocalWorkspace => workspace;

    public ISkillDirectory ProjectSkills(IReadOnlyList<string> protectedPaths)
    {
        return SkillDirectory.ForWorkspace(workspace, protectedPaths);
    }

    public async Task<string[]> VerifiedPathsAsync(Guid changeId, CancellationToken token)
    {
        var preview = (await recovery.ReadAsync(changeId, token)).Preview;
        var unavailable = preview.ChangeId != changeId || preview.RecordRunId != preview.RunId ||
            preview.RecordState != "Committed" || !preview.Blockers.IsEmpty || !preview.Conflicts.IsEmpty;
        return unavailable ? [] : [.. preview.Changes.SelectMany(c => c.Summary.MoveTo is { } other
            ? new[] { c.Summary.Path, other } : [c.Summary.Path])];
    }

    public Task<WorkspaceResult<DirectoryListing>> ListDirectoryAsync(DirectoryQuery query,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => session.ListDirectory(query, cancellationToken), static listing => listing, cancellationToken);
    }

    public Task<WorkspaceResult<FileMatches>> FindFilesAsync(FileQuery query, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => session.FindFiles(query, cancellationToken), static files => files, cancellationToken);
    }

    public Task<WorkspaceResult<TextMatches>> SearchTextAsync(TextQuery query, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => session.SearchText(query, cancellationToken), static hits => hits, cancellationToken);
    }

    public Task<WorkspaceResult<ReadResult>> ReadFileAsync(string path, int startLine = 1, int? endLine = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => session.ReadFile(path, startLine, endLine, cancellationToken),
            static read => read.File, cancellationToken);
    }

    public Task<WorkspaceResult<ImageReadResult>> ReadImageAsync(string path, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(() => session.ReadImage(path, cancellationToken), static read => read.Image, cancellationToken);
    }

    public async Task<WorkspaceResult<BashResult>> BashAsync(string command, string workdir = ".", int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        // The two pipes drain concurrently. Only retain the larger snapshot if the normal receipt was cut.
        var stdout = new OutputBuffer();
        var stderr = new OutputBuffer();
        var capture = new BashCapture((text, error) => (error ? stderr : stdout).Append(text));
        var result = await ExecuteAsync(() => session.Bash(command, workdir, timeoutSeconds, cancellationToken, capture),
            static output => output, cancellationToken);
        if (result.Data is not { OutputTruncated: true } data)
            return result;
        var extra = stdout.Length + stderr.Length - data.Stdout.Length - data.Stderr.Length;
        lock (_captureBudget)
        {
            if (capture.OutputIncomplete || extra < 0 || extra > _extraCharacters)
                return result with { CaptureIncomplete = true };
            _extraCharacters -= extra;
        }
        return result with
        {
            Data = data with { Stdout = stdout.Text, Stderr = stderr.Text },
            CaptureIncomplete = stdout.Truncated || stderr.Truncated
        };
    }

    private sealed class OutputBuffer
    {
        private readonly StringBuilder _text = new();
        internal bool Truncated { get; private set; }
        internal int Length => _text.Length;
        internal string Text => _text.ToString(0, Length > 0 && char.IsHighSurrogate(_text[^1]) ? Length - 1 : Length);

        internal void Append(ReadOnlySpan<char> text)
        {
            var keep = Math.Min(text.Length, 128 * 1024 - Length);
            _text.Append(text[..keep]);
            Truncated |= keep != text.Length;
        }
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
