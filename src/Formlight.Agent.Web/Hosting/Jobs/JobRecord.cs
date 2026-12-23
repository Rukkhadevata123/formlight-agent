using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;

namespace Formlight.Agent.Web.Hosting.Jobs;

internal sealed record JobRecord(Guid ConversationId, Guid TurnId, string ToolCallId, Guid OperationId, Guid JobId,
    WorkspaceBinding Target, DateTimeOffset Submitted, string RequestHash, string? Artifact, LogWindow Stdout, LogWindow Stderr,
    string Phase = "Submitting", Guid? RunId = null, Guid? CallId = null, long? SessionNumber = null,
    DateTimeOffset? Finished = null, string? Outcome = null, string? Cleanup = null, int? ExitCode = null,
    string? Error = null, long? ArtifactBytes = null, int Admission = 0)
{
    internal bool Active => Outcome is null;

    // Explicit projection keeps workspace identity and other private receipt fields out of model input.
    internal ToolResult ToToolResult(JobQuery query)
    {
        if (query.StdoutCursor > Stdout.Cursor || query.StderrCursor > Stderr.Cursor)
            return new(ToolStatus.Failed, "Output cursor is ahead of this job.");
        var (stdout, stdoutGap) = Stdout.Since(query.StdoutCursor);
        var (stderr, stderrGap) = Stderr.Since(query.StderrCursor);
        var gap = stdoutGap || stderrGap;
        var incomplete = Stdout.Incomplete || Stderr.Incomplete;
        var text = JsonSerializer.Serialize(new
        {
            data = new
            {
                JobId,
                OperationId,
                Phase,
                ExitCode,
                Artifact,
                ArtifactBytes,
                stdoutCursor = Stdout.Cursor,
                stderrCursor = Stderr.Cursor,
                gap,
                logIncomplete = incomplete,
                outputTruncated = gap || incomplete,
                stdout,
                stderr
            },
            CallId,
            outcome = Outcome ?? "Accepted",
            Cleanup,
            Error
        }, JsonSerializerOptions.Web);
        return new(Outcome == "Uncertain" ? ToolStatus.Uncertain : ToolStatus.Completed, text) { OutputId = Guid.NewGuid() };
    }
}
