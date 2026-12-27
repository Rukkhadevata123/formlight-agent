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
    WorkspaceBinding Target { get; }

    /// <summary>Verified local directory for host-side discovery. Remote workspaces expose no local path.</summary>
    ProjectWorkspace? LocalWorkspace { get; }

    /// <summary>Open project skill discovery for this turn. Local exclusions never cross the transport.</summary>
    ISkillDirectory ProjectSkills(IReadOnlyList<string> protectedPaths);

    /// <summary>Paths still matching a verified local write. No restoration or approval capability.</summary>
    Task<string[]> VerifiedPathsAsync(Guid changeId, CancellationToken token)
    {
        return Task.FromResult(Array.Empty<string>());
    }

    /// <summary>List immediate non-excluded subdirectories and files in a workspace directory.</summary>
    Task<WorkspaceResult<DirectoryListing>> ListDirectoryAsync(DirectoryQuery query,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new WorkspaceResult<DirectoryListing>(ToolStatus.Failed, null, "NotSupported",
            "NotStarted", null, "Directory listing is available only for local workspaces."));
    }

    /// <summary>Discover bounded workspace-relative paths in the current checkout.</summary>
    Task<WorkspaceResult<FileMatches>> FindFilesAsync(FileQuery query, CancellationToken cancellationToken = default);

    /// <summary>Search the current checkout and return one-based matching lines and their context.</summary>
    Task<WorkspaceResult<TextMatches>> SearchTextAsync(TextQuery query, CancellationToken cancellationToken = default);

    /// <summary>Read UTF-8 text with one-based inclusive line bounds.</summary>
    Task<WorkspaceResult<ReadResult>> ReadFileAsync(string path, int startLine = 1, int? endLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>Read a bounded PNG, JPEG or WebP image from a relative workspace path.</summary>
    Task<WorkspaceResult<ImageReadResult>> ReadImageAsync(string path, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new WorkspaceResult<ImageReadResult>(ToolStatus.Failed, null, "NotSupported",
            "NotStarted", null, "Image reading is not supported by this workspace session."));
    }

    /// <summary>Run one non-interactive command in a relative directory.</summary>
    Task<WorkspaceResult<BashResult>> BashAsync(string command, string workdir = ".", int timeoutSeconds = 30,
        CancellationToken cancellationToken = default);

    /// <summary>Pass the preview revision when committing a reviewed patch.</summary>
    Task<WorkspaceResult<PatchApplyResult>> ApplyPatchAsync(string patch, bool dryRun,
        CancellationToken cancellationToken = default, string? expectedRevision = null);
}

/// <summary>Dispatch status and the execution facts actually received. Missing facts stay unknown.</summary>
public sealed record WorkspaceResult<T>(ToolStatus Status, Guid? CallId, string? Outcome, string? Cleanup,
    T? Data, string? Error, PatchReceipt? Patch = null) where T : class
{
    /// <summary>When the original Bash receipt was truncated, whether extended local capture also lost data.</summary>
    public bool? CaptureIncomplete { get; init; }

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
