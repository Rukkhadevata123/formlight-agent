using System.Text;
using System.Text.Json;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;
using Formlight.Execution.Patching;

namespace Formlight.Agent.Tools;

/// <summary>Expose only workspace-relative operations to the model.</summary>
public static class WorkspaceTools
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
        Converters = { new JsonStringEnumConverter<PatchCommitState>() }
    };

    private sealed record ReadArguments(string Path, int StartLine = 1, int? EndLine = null);
    private sealed record BashArguments(string Command, string Workdir = ".", int TimeoutSeconds = 30);

    private sealed record PatchArguments(string Patch, bool DryRun);

    // Export the same constructor requirements and wire names used by Prepare.
    private static readonly JsonElement ReadSchema = Schema<ReadArguments>();
    private static readonly JsonElement BashSchema = Schema<BashArguments>();

    private static JsonElement Schema<T>()
    {
        var options = new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true };
        return JsonSerializer.SerializeToElement(Arguments.GetJsonSchemaAsNode(typeof(T), options));
    }

    /// <summary>Patch dispatch is opt-in. Ordinary repository questions expose only read_file and bash.</summary>
    public static IAgentTool[] Create(IWorkspaceSession session, bool includePatch = false, Func<string, string>? redact = null,
        JobTools? jobs = null)
    {
        IAgentTool[] tools =
        [
            ReadFile(async (path, start, end, token) =>
                ForModel(await session.ReadFileAsync(path, start, end, token))),
            new BashTool(session)
        ];
        if (includePatch)
            tools = [.. tools, new PatchTool(session)];
        if (jobs is not null)
        {
            if (includePatch)
                tools = [.. tools, new StartJobTool(jobs)];
            tools = [.. tools, new JobStatusTool(jobs)];
        }
        return redact is null ? tools : [.. tools.Select(tool => new FilteredTool(tool, redact))];
    }

    private sealed class FilteredTool(IAgentTool tool, Func<string, string> redact) : IAgentTool
    {
        public ToolDefinition Definition => tool.Definition;

        public ToolOperation Prepare(JsonElement arguments)
        {
            var run = tool.Prepare(arguments);
            return async (call, token) =>
            {
                var result = await run(call, token);
                return result with { Content = redact(result.Content) };
            };
        }
    }

    /// <summary>Use the same validation for the offline reader and a real workspace.</summary>
    public static IAgentTool ReadFile(Func<string, int, int?, CancellationToken, Task<ToolResult>> read)
    {
        return new ReadFileTool(read);
    }

    private static ToolResult ForModel<T>(WorkspaceResult<T> result) where T : class
    {
        return new(result.Status, JsonSerializer.Serialize(new
        {
            result.CallId,
            result.Outcome,
            result.Cleanup,
            result.Data,
            result.Error,
            result.Patch
        }, ToolJson));
    }

    private static void ValidatePath(string path)
    {
        // Validate the same syntax regardless of the host OS. The execution
        // service still owns filesystem access checks, including private files.
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.StartsWith('/') ||
            path.AsSpan().ContainsAny('\0', '\\', ':'))
        {
            throw new JsonException("Expected a relative path up to 1024 characters with / separators.");
        }
        var depth = 0;
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".")
                continue;
            depth += part == ".." ? -1 : 1;
            if (depth < 0)
                throw new JsonException("Path escapes the workspace.");
        }
    }

    private sealed class ReadFileTool(Func<string, int, int?, CancellationToken, Task<ToolResult>> read) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new(
            "read_file", "Read a relative path. Optional start_line and end_line are 1-based and inclusive.", ReadSchema);

        public ToolOperation Prepare(JsonElement arguments)
        {
            var input = arguments.Deserialize<ReadArguments>(Arguments)!;
            ValidatePath(input.Path);
            return input.StartLine < 1 || input.EndLine < input.StartLine
                ? throw new JsonException("Expected positive line numbers with end_line >= start_line.")
                : (_, token) => read(input.Path, input.StartLine, input.EndLine, token);
        }
    }

    private sealed class PatchTool(IWorkspaceSession session) : IAgentTool
    {
        private string? _preview;

        public ToolDefinition Definition { get; } = new("apply_patch",
            """
            Preview with dry_run=true. Check the diff, then send the identical patch with dry_run=false
            in a later request. Use relative paths and LF. Example:
            *** Begin Patch
            *** Update File: path.txt
            @@
            -old line
            +new line
            *** End Patch
            For new files use *** Add File: path.txt with +lines. For removal use *** Delete File: path.txt.
            """, Schema<PatchArguments>(), MayWrite: true);

        public ToolOperation Prepare(JsonElement arguments)
        {
            var input = arguments.Deserialize<PatchArguments>(Arguments)!;
            if (string.IsNullOrWhiteSpace(input.Patch) || Encoding.UTF8.GetByteCount(input.Patch) > 1024 * 1024)
                throw new JsonException("Expected a non-empty patch up to 1 MiB.");
            // Preparation sees only earlier responses. A preview in this batch cannot authorize its own commit.
            var reviewed = _preview;
            return async (_, token) =>
            {
                if (!input.DryRun && (reviewed != input.Patch || _preview != reviewed))
                    return new ToolResult(ToolStatus.Failed, "Preview this exact patch in an earlier response before committing.");
                _preview = null;
                var result = await session.ApplyPatchAsync(input.Patch, input.DryRun, token);
                if (input.DryRun && result.Status == ToolStatus.Completed)
                    _preview = input.Patch;
                return ForModel(result);
            };
        }
    }

    private sealed class BashTool(IWorkspaceSession session) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("bash",
            "Run command in Bash. Optional relative workdir (default .) and timeout_seconds (1..600, default 30). " +
            "Check exitCode, timedOut and outputTruncated in data.", BashSchema, MayWrite: true);

        public ToolOperation Prepare(JsonElement arguments)
        {
            var input = arguments.Deserialize<BashArguments>(Arguments)!;
            ValidateCommand(input.Command, input.Workdir, input.TimeoutSeconds);
            return async (_, token) => ForModel(await session.BashAsync(
                input.Command, input.Workdir, input.TimeoutSeconds, token));
        }
    }

    private static void ValidateCommand(string command, string workdir, int timeoutSeconds)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Contains('\0') || Encoding.UTF8.GetByteCount(command) > 65536)
            throw new JsonException("Expected a non-empty command up to 65536 UTF-8 bytes without NUL.");
        if (timeoutSeconds is < 1 or > 600)
            throw new JsonException("timeout_seconds must be between 1 and 600.");
        ValidatePath(workdir);
    }

    private sealed class StartJobTool(JobTools jobs) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("start_job",
            "For requested long builds/tests only. Run Bash beyond this turn (timeout_seconds 1..600, default 600). " +
            "Optional workdir and one expected artifact path are workspace-relative. Report the jobId, then end the turn. " +
            "Submission is not success. Do not resubmit, poll or queue dependent writes.", Schema<JobRequest>(), MayWrite: true);

        public ToolOperation Prepare(JsonElement arguments)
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

        public ToolOperation Prepare(JsonElement arguments)
        {
            var query = arguments.Deserialize<JobQuery>(Arguments)!;
            return query.StdoutCursor < 0 || query.StderrCursor < 0 || query.JobId == Guid.Empty
                ? throw new JsonException("Expected a valid job and non-negative cursors.")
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
