using Formlight.Execution;
using Formlight.Execution.Processes;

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
        var key = new WorkspaceKey(project, workspace);
        var entries = await _runtime.ListAsync(cancellationToken);
        var entry = entries.SingleOrDefault(item => item.Key == key && item.Available)
            ?? throw new InvalidDataException("The requested workspace is unavailable.");
        const string prefix = "refs/heads/";
        var target = entry.Head?.StartsWith(prefix, StringComparison.Ordinal) == true
            ? new WorkspaceTarget(project, workspace, entry.Head[prefix.Length..], null)
            : new WorkspaceTarget(project, workspace, null, entry.Head);
        target.Verify(expectedBranch, expectedCommit);

        var session = await _runtime.OpenAsync(new(project), new(workspace),
            new SessionCaller("local", Guid.NewGuid().ToString("N")), SessionAccess.Bash | SessionAccess.Patch, cancellationToken);
        return new LocalWorkspaceSession(session, target);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        return _runtime.DisposeAsync();
    }
}
