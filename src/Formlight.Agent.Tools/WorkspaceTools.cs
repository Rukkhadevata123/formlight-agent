using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;
using Formlight.Execution.Patching;

namespace Formlight.Agent.Tools;

/// <summary>Expose only workspace-relative operations to the model.</summary>
public static partial class WorkspaceTools
{
    private static readonly JsonSerializerOptions Arguments = new()
    {
        TypeInfoResolver = JsonSerializerOptions.Default.TypeInfoResolver,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private static readonly JsonSerializerOptions ToolJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter<PatchCommitState>() }
    };

    private sealed record ReadArguments(string Path, int StartLine = 1, int? EndLine = null);
    private sealed record BashArguments(string Command, string Workdir = ".", int TimeoutSeconds = 30, bool Verify = false);

    private sealed record PatchArguments(string Patch);
    private sealed record CommitArguments(Guid PreviewId);

    // Export the same constructor requirements and wire names used by Prepare.
    private static readonly JsonElement ReadSchema = Schema<ReadArguments>();
    private static readonly JsonElement BashSchema = Schema<BashArguments>();

    private static JsonElement Schema<T>()
    {
        var options = new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true };
        return JsonSerializer.SerializeToElement(Arguments.GetJsonSchemaAsNode(typeof(T), options));
    }

    /// <summary>Patch dispatch is opt-in. Output lookups use only the current turn.</summary>
    public static IAgentTool[] Create(IWorkspaceSession session, bool includePatch = false, Func<string, string>? redact = null,
        JobTools? jobs = null, SkillReader? skills = null, bool reviewing = false, bool planning = false, bool jobStatusOnly = false,
        IReadOnlySet<string>? openedSkills = null, bool includeImage = false)
    {
        IAgentTool[] tools =
        [
            ReadFile(async (path, start, end, token) =>
            {
                var result = await session.ReadFileAsync(path, start, end, token);
                return ForModel(result) with { Observation = new ToolObservation.Read(path, start, end, ResultHash(result)) };
            }, parallelReadOnly: true),
            .. includeImage ? [new ReadImageTool(session)] : Array.Empty<IAgentTool>(),
            new FindFilesTool(session),
            new SearchTextTool(session),
            .. reviewing || planning ? Array.Empty<IAgentTool>() : [new BashTool(session)],
            new ReadOutputTool()
        ];
        if ((reviewing || planning) && (includePatch || jobs is not null && !jobStatusOnly))
            throw new ArgumentException("Read-only modes do not allow patches or jobs.");
        if (includePatch)
        {
            var preview = new PatchTool(session);
            tools = [.. tools, preview, new CommitTool(preview)];
        }
        if (jobs is not null)
        {
            if (includePatch)
                tools = [.. tools, new StartJobTool(jobs)];
            tools = [.. tools, new JobStatusTool(jobs)];
        }
        if (skills is not null)
            tools = [.. tools, new ReadSkillTool(skills, openedSkills)];
        return redact is null ? tools : [.. tools.Select(tool => new FilteredTool(tool, redact))];
    }

    private sealed class FilteredTool(IAgentTool tool, Func<string, string> redact) : IAgentTool
    {
        public ToolDefinition Definition => tool.Definition;

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var run = tool.Prepare(context, arguments);
            return async (call, token) =>
            {
                var result = await run(call, token);
                return result with
                {
                    Content = redact(result.Content),
                    CompactContent = result.CompactContent is { } compact ? redact(compact) : null,
                    HistorySummary = result.HistorySummary is { } summary ? redact(summary) : null
                };
            };
        }
    }

    /// <summary>Use the same validation for the offline reader and a real workspace.</summary>
    public static IAgentTool ReadFile(Func<string, int, int?, CancellationToken, Task<ToolResult>> read,
        bool parallelReadOnly = false)
    {
        return new ReadFileTool(read, parallelReadOnly);
    }

    private static ToolResult ForModel<T>(WorkspaceResult<T> result) where T : class
    {
        return new(result.Status, SerializeResult(result, result.Data)) { OutputId = result.CallId };
    }

    private static int ResultHash<T>(WorkspaceResult<T> result) where T : class
    {
        return HashCode.Combine(result.Status, result.Outcome, result.Cleanup, result.Data, result.Error);
    }

    private static string SerializeResult<T>(WorkspaceResult<T> result, object? data) where T : class
    {
        return JsonSerializer.Serialize(new
        {
            result.CallId,
            result.Outcome,
            result.Cleanup,
            Data = data,
            result.Error,
            result.Patch
        }, ToolJson);
    }

    private static void ValidatePath(string path)
    {
        if (WorkspaceText.PathError(path) is { } error)
            throw new JsonException(error);
    }

    private sealed class ReadFileTool(Func<string, int, int?, CancellationToken, Task<ToolResult>> read,
        bool parallelReadOnly = false) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new(
            "read_file", "Read a relative path. Optional start_line and end_line are 1-based and inclusive.",
            ReadSchema, ParallelReadOnly: parallelReadOnly);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var input = arguments.Deserialize<ReadArguments>(Arguments)!;
            ValidatePath(input.Path);
            return !WorkspaceText.ValidLines(input.StartLine, input.EndLine)
                ? throw new ToolArgumentException("start_line/end_line", "Use positive line numbers with end_line >= start_line.")
                : (_, token) => read(input.Path, input.StartLine, input.EndLine, token);
        }
    }

    private sealed class PatchTool(IWorkspaceSession session) : IAgentTool
    {
        private sealed record Preview(Guid Turn, Guid Id, string Patch, string Diff, string? Revision);
        private Preview? _preview;

        public ToolDefinition Definition { get; } = new("apply_patch",
            """
            Preview only. Replaces any earlier preview. Check data.diff, then pass the returned callId as
            preview_id to commit_patch in a later request. Use relative paths and LF. Example:
            *** Begin Patch
            *** Update File: path.txt
            @@
            -old line
            +new line
            *** End Patch
            For new files use *** Add File: path.txt with +lines. For removal use *** Delete File: path.txt.
            """, Schema<PatchArguments>());

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var input = arguments.Deserialize<PatchArguments>(Arguments)!;
            return string.IsNullOrWhiteSpace(input.Patch) || Encoding.UTF8.GetByteCount(input.Patch) > 1024 * 1024
                ? throw new JsonException("Expected a non-empty patch up to 1 MiB.")
                : (_, token) => PreviewAsync(context.TurnId, input.Patch, token);
        }

        private async Task<ToolResult> PreviewAsync(Guid turn, string patch, CancellationToken token)
        {
            _preview = null;
            var result = await session.ApplyPatchAsync(patch, true, token);
            if (result is { Status: ToolStatus.Completed, CallId: { } id, Data: { DryRun: true, Commit: null } data })
            {
                _preview = new(turn, id, patch, data.Diff, data.Revision);
                return ForModel(result with { Data = data with { Revision = null } }) with
                {
                    Observation = new ToolObservation.Patch(Preview: true)
                };
            }
            return ForModel(result);
        }

        internal ToolOperation Commit(Guid turnId, Guid id)
        {
            // Preparation sees only earlier responses. Consume before dispatch, even on conflict or lost reply.
            var reviewed = _preview;
            return async (_, token) =>
            {
                if (reviewed is null || id != reviewed.Id || turnId != reviewed.Turn ||
                    !ReferenceEquals(Interlocked.CompareExchange(ref _preview, null, reviewed), reviewed))
                {
                    return new ToolResult(ToolStatus.Failed, "Use the latest successful apply_patch callId from an earlier response in this turn, once.");
                }
                if (string.IsNullOrEmpty(reviewed.Revision))
                    return new ToolResult(ToolStatus.Failed, "This execution host cannot verify a reviewed patch. Nothing was written. Do not bypass with Bash.");
                var result = await session.ApplyPatchAsync(reviewed.Patch, false, token, reviewed.Revision);
                return CommitEvidence(result, reviewed.Diff);
            };
        }

        private static ToolResult CommitEvidence(WorkspaceResult<PatchApplyResult> result, string previewDiff)
        {
            var full = ForModel(result);
            if (result.Status != ToolStatus.Completed ||
                result.Data is not { DryRun: false, Commit: { State: "Committed", CleanupIncomplete: false } commit } data ||
                result.Patch is { RecordVerified: false } or { CleanupIncomplete: true })
            {
                return full;
            }
            var verified = result.Patch is { RecordVerified: true } receipt && receipt.ChangeId == commit.ChangeId &&
                receipt.RunId == commit.RunId && receipt.VerifiedState == PatchCommitState.Committed;
            full = full with
            {
                Observation = new ToolObservation.Patch(Preview: false)
                {
                    VerifiedChange = verified ? commit.ChangeId : null
                }
            };
            if (data.Diff.Length == 0 || data.Diff != previewDiff)
                return full;

            // Build both views from the receipt. Later turns may no longer include the preview.
            var compact = new { data.DryRun, data.Changes, data.Statistics, data.Commit, diffMatchesPreview = true };
            var summary = new
            {
                commit.State,
                commit.ChangeId,
                result.Patch?.RecordVerified,
                diffMatchesPreview = true,
                data.Statistics.AddedLines,
                data.Statistics.RemovedLines,
                fileCount = data.Changes.Length,
                files = data.Changes.Select(file => new
                {
                    file.Summary.Action,
                    file.Summary.Path,
                    file.Summary.MoveTo,
                    file.Statistics.AddedLines,
                    file.Statistics.RemovedLines
                })
            };
            return full with
            {
                CompactContent = SerializeResult(result, compact),
                HistorySummary = JsonSerializer.Serialize(summary, ToolJson)
            };
        }
    }

    private sealed class CommitTool(PatchTool patches) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("commit_patch",
            "Write the most recent preview once. Use its callId as preview_id. Inspect the commit receipt; never retry an uncertain write.",
            Schema<CommitArguments>(), MayWrite: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            if (arguments.TryGetProperty("preview_id", out var id) &&
                (id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var guid) || guid == Guid.Empty))
            {
                throw new ToolArgumentException("preview_id", "Copy the UUID from the most recent successful preview in this turn.");
            }
            var input = arguments.Deserialize<CommitArguments>(Arguments)!;
            return patches.Commit(context.TurnId, input.PreviewId);
        }
    }

    private sealed class BashTool(IWorkspaceSession session) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("bash",
            "Run command in Bash. Optional relative workdir (default .) and timeout_seconds (1..600, default 30). " +
            "Set verify=true for a build, test or explicit acceptance check, never for exploration. " +
            "Check exitCode, timedOut and outputTruncated in data. captureIncomplete=false means local capture recovered the full log.",
            BashSchema, MayWrite: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var input = arguments.Deserialize<BashArguments>(Arguments)!;
            ValidateCommand(input.Command, input.Workdir, input.TimeoutSeconds);
            return async (_, token) =>
            {
                var result = await session.BashAsync(input.Command, input.Workdir, input.TimeoutSeconds, token);
                var exit = result is { Status: ToolStatus.Completed, Cleanup: "Complete", Data.TimedOut: false }
                    ? result.Data.ExitCode : null;
                var receipt = result is { CaptureIncomplete: { } incomplete, Data: { } data }
                    ? new ToolResult(result.Status, SerializeResult(result, new
                    {
                        data.ExitCode,
                        data.Stdout,
                        data.Stderr,
                        data.TimedOut,
                        data.OutputTruncated,
                        captureIncomplete = incomplete
                    }))
                    { OutputId = result.CallId }
                    : ForModel(result);
                return receipt with
                {
                    Observation = new ToolObservation.Command(input.Command, input.Workdir, input.Verify, exit, ResultHash(result)),
                    HistorySummary = input.Verify ? JsonSerializer.Serialize(new
                    {
                        input.Verify,
                        exitCode = exit,
                        result.Outcome,
                        result.Cleanup,
                        input.Workdir,
                        input.Command
                    }, ToolJson) : null
                };
            };
        }
    }

    private static void ValidateCommand(string command, string workdir, int timeoutSeconds)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0') || Encoding.UTF8.GetByteCount(command) > 65536)
            throw new JsonException("Expected a non-empty command up to 65536 UTF-8 bytes without NUL.");
        if (timeoutSeconds is < 1 or > 600)
            throw new ToolArgumentException("timeout_seconds", "Use 1..600 seconds.");
        ValidatePath(workdir);
    }

    private sealed class StartJobTool(JobTools jobs) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("start_job",
            "For requested long builds/tests only. Run Bash beyond this turn (timeout_seconds 1..600, default 600). " +
            "Optional workdir and one expected artifact path are workspace-relative. Report the jobId, then end the turn. " +
            "Submission is not success. Do not resubmit, poll or queue dependent writes.", Schema<JobRequest>(), MayWrite: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var input = arguments.Deserialize<JobRequest>(Arguments)!;
            ValidateCommand(input.Command, input.Workdir, input.TimeoutSeconds);
            if (input.Artifact is not null)
                ValidatePath(input.Artifact);
            return async (call, token) =>
            {
                try { return await jobs.Start(call, input, token); }
                catch (IOException)
                {
                    // Look up the original admission. Never repeat a submission with a missing acknowledgement.
                    return jobs.Find(call, input) ?? new ToolResult(ToolStatus.Uncertain, "Unconfirmed submission. Do not retry.");
                }
            };
        }
    }

    private sealed class JobStatusTool(JobTools jobs) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("job_status",
            "Inspect this conversation's last background build or a specific job_id, without waiting. " +
            "Pass previous stdout_cursor and stderr_cursor for increments. Check gap, outcome, cleanup and exitCode.",
            Schema<JobQuery>());

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var query = arguments.Deserialize<JobQuery>(Arguments)!;
            return query.StdoutCursor < 0 || query.StderrCursor < 0 || query.JobId == Guid.Empty
                ? throw new ToolArgumentException("job_id/stdout_cursor/stderr_cursor", "Use a valid job UUID and non-negative cursors.")
                : (_, _) => Task.FromResult(jobs.Query(query));
        }
    }
}

/// <summary>A request for the conversation owner to run a command independently of a model turn.</summary>
public sealed record JobRequest(string Command, string Workdir = ".", int TimeoutSeconds = 600, string? Artifact = null);

/// <summary>Resume a job's output after the last observed UTF-16 offsets.</summary>
public sealed record JobQuery(Guid? JobId = null, long StdoutCursor = 0, long StderrCursor = 0);

/// <summary>Optional callbacks bound to one conversation on a long-lived host.</summary>
public sealed record JobTools(Func<ToolCall, JobRequest, CancellationToken, Task<ToolResult>> Start,
    Func<ToolCall, JobRequest, ToolResult?> Find, Func<JobQuery, ToolResult> Query);
