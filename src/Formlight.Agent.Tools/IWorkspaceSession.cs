using Formlight.Agent.Core;
using Formlight.Execution;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;

namespace Formlight.Agent.Tools;

/// <summary>One execution host shared by independent conversations. Dispose the sessions before the host.</summary>
public interface IWorkspaceHost : IAsyncDisposable
{
    /// <summary>Open a session after checking the selected workspace and any expected Git reference.</summary>
    Task<IWorkspaceSession> OpenAsync(string project, string workspace, string? expectedBranch = null,
        string? expectedCommit = null, CancellationToken cancellationToken = default);
}

/// <summary>A single host-selected workspace. Disposing the session drains only its own work.</summary>
/// <remarks>Cancellation during execution can close the whole session. A failed close is reported by
/// DisposeAsync independently of command results.</remarks>
public interface IWorkspaceSession : IAsyncDisposable
{
    /// <summary>The target observed during discovery.</summary>
    WorkspaceTarget Target { get; }

    /// <summary>Read UTF-8 text with one-based inclusive line bounds.</summary>
    Task<WorkspaceResult<ReadResult>> ReadFileAsync(string path, int startLine = 1, int? endLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>Run one non-interactive command in a relative directory.</summary>
    Task<WorkspaceResult<BashResult>> BashAsync(string command, string workdir = ".", int timeoutSeconds = 30,
        CancellationToken cancellationToken = default);

    /// <summary>Explicitly choose between previewing and committing a patch.</summary>
    Task<WorkspaceResult<PatchApplyResult>> ApplyPatchAsync(string patch, bool dryRun,
        CancellationToken cancellationToken = default);
}

/// <summary>Public workspace identity, without an endpoint, local root or session capability.</summary>
public sealed record WorkspaceTarget(string ProjectId, string WorkspaceId, string? Branch, string? Commit)
{
    /// <summary>Reject a different branch or detached commit before granting a work session.</summary>
    public void Verify(string? expectedBranch, string? expectedCommit)
    {
        if (expectedBranch is not null && Branch != expectedBranch || expectedCommit is not null && Commit != expectedCommit)
            throw new InvalidDataException("The workspace Git state does not match the host's selection.");
    }
}

/// <summary>Dispatch status and the execution facts actually received. Missing facts stay unknown.</summary>
public sealed record WorkspaceResult<T>(ToolStatus Status, Guid? CallId, string? Outcome, string? Cleanup,
    T? Data, string? Error, PatchReceipt? Patch = null) where T : class
{
    /// <summary>Map confirmed execution outcomes identically for both hosts, independently of process exit codes.</summary>
    public static WorkspaceResult<T> FromExecution(Guid? callId, CallOutcome outcome, string? cleanup,
        T? data, string? error, PatchReceipt? patch = null)
    {
        var status = outcome switch
        {
            CallOutcome.Completed => ToolStatus.Completed,
            CallOutcome.Cancelled => ToolStatus.Cancelled,
            CallOutcome.Uncertain or CallOutcome.PartialFailure => ToolStatus.Uncertain,
            _ => ToolStatus.Failed
        };
        return new(status, callId, outcome.ToString(), cleanup, data, error, patch);
    }
}
