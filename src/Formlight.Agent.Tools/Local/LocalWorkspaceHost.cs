using Formlight.Agent.Core;
using Formlight.Execution;
using Formlight.Execution.Processes;
using Formlight.Execution.Recovery;

namespace Formlight.Agent.Tools.Local;

/// <summary>Owns one in-process runtime for a host-selected set of directories.</summary>
/// <remarks>Construction reserves the validated catalog until disposal. Conflicts never trigger a fallback.</remarks>
public sealed class LocalWorkspaceHost(WorkspaceCatalog catalog, string? bashPath = null) : IWorkspaceHost
{
    private readonly ExecutionRuntime _runtime = new(catalog, BashExecutable.Find(bashPath), 128, TimeSpan.FromMinutes(30));

    /// <inheritdoc/>
    public async Task<IWorkspaceSession> OpenAsync(string project, string workspace, string? expectedBranch = null,
        string? expectedCommit = null, CancellationToken cancellationToken = default)
    {
        var (session, target) = await OpenBoundAsync(project, workspace, expectedBranch, expectedCommit, cancellationToken);
        return new LocalWorkspaceSession(session, target, catalog.GetWorkspace(new(project, workspace)),
            _runtime.Recovery(new(project), new(workspace)));
    }

    /// <summary>Host-only recovery coordinator; never exposed through IWorkspaceSession or model tools.</summary>
    public LocalRecoverySession Recovery(string project, string workspace)
    {
        return _runtime.Recovery(new(project), new(workspace));
    }

    /// <summary>Open a separate session for a host-owned command. Its owner must await completion and close it.</summary>
    public async Task<ExecutionRuntime.ExecutionSession> OpenJobAsync(WorkspaceBinding expected, CancellationToken token)
    {
        var (session, target) = await OpenBoundAsync(expected.ProjectId, expected.WorkspaceId, expected.Branch,
            expected.Commit, token);
        if (target == expected)
            return session;
        await session.CloseAsync();
        throw new InvalidDataException("The background workspace changed.");
    }

    private async Task<(ExecutionRuntime.ExecutionSession, WorkspaceBinding)> OpenBoundAsync(string project, string workspace,
        string? expectedBranch, string? expectedCommit, CancellationToken cancellationToken)
    {
        var key = new WorkspaceKey(project, workspace);
        var entries = await _runtime.ListAsync(cancellationToken);
        var entry = entries.SingleOrDefault(item => item.Key == key && item.Available)
            ?? throw new InvalidDataException("The requested workspace is unavailable.");
        const string prefix = "refs/heads/";
        var directory = catalog.GetWorkspace(key);
        var branch = entry.Head?.StartsWith(prefix, StringComparison.Ordinal) == true;
        var repository = entry.Head is not null ? await GitWorktree.CommonDirectoryAsync(directory.Root, cancellationToken) : null;
        var target = new WorkspaceBinding(project, workspace, branch ? entry.Head![prefix.Length..] : null,
            branch ? null : entry.Head, $"local:{Environment.MachineName}", Identity(directory.Identity),
            repository is null ? null : Identity(WorkspaceStorage.DirectoryIdentity(repository)));
        target.Verify(expectedBranch, expectedCommit);

        var session = await _runtime.OpenAsync(new(project), new(workspace),
            new SessionCaller("local", Guid.NewGuid().ToString("N")), SessionAccess.Bash | SessionAccess.Patch, cancellationToken);
        return (session, target);
    }

    private static string Identity(RecoveryFileIdentity identity)
    {
        return $"{identity.Device:X16}-{identity.File:X16}";
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        return _runtime.DisposeAsync();
    }
}
