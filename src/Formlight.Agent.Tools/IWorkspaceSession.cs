using Formlight.Agent.Core;

namespace Formlight.Agent.Tools;

/// <summary>A single host-selected workspace. Disposing the session closes its remote handle.</summary>
/// <remarks>Cancellation during execution can close the whole session. Give each conversation
/// its own binding. A failed close is reported by DisposeAsync independently of command results.</remarks>
public interface IWorkspaceSession : IAsyncDisposable
{
    /// <summary>The branch or detached commit seen during discovery, when available.</summary>
    WorkspaceTarget Target { get; }

    /// <summary>Read UTF-8 text with one-based inclusive line bounds.</summary>
    Task<WorkspaceResult<FileRead>> ReadFileAsync(string path, int startLine = 1, int? endLine = null,
        CancellationToken cancellationToken = default);

    /// <summary>Run one non-interactive command in a relative directory.</summary>
    Task<WorkspaceResult<BashOutput>> BashAsync(string command, string workdir = ".", int timeoutSeconds = 30,
        CancellationToken cancellationToken = default);
}

/// <summary>Public workspace identity, without an endpoint, local root or session capability.</summary>
public sealed record WorkspaceTarget(string ProjectId, string WorkspaceId, string? Branch, string? Commit);

/// <summary>Text as read, including original line endings and the actual range returned.</summary>
public sealed record FileRead(string Path, int StartLine, int EndLine, int TotalLines, bool Truncated, string Content);

/// <summary>A completed process can have a nonzero exit code. A timeout can still have output.</summary>
public sealed record BashOutput(int? ExitCode, string Stdout, string Stderr, bool TimedOut, bool OutputTruncated);

/// <summary>Dispatch status and the execution facts actually received. Missing facts stay unknown.</summary>
public sealed record WorkspaceResult<T>(ToolStatus Status, Guid? CallId, string? Outcome, string? Cleanup,
    T? Data, string? Error) where T : class;
