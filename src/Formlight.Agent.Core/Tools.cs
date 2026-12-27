using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>The name, instructions and JSON argument schema exposed to the model.</summary>
public sealed record ToolDefinition(string Name, string Description, JsonElement Parameters,
    bool MayWrite = false, bool ParallelReadOnly = false);

/// <summary>One complete call with its original ID and assembled JSON arguments.</summary>
public sealed record ToolCall(string Id, string Name, string Arguments)
{
    /// <summary>Host-generated identity checkpointed before dispatch, independent of provider call IDs.</summary>
    public Guid? OperationId { get; init; }

    /// <summary>Current-source or command output eligible for historical evidence, including its saved pages.</summary>
    [JsonIgnore]
    public bool IsWorkspaceEvidence => Name is "read_file" or "read_image" or "find_files" or "search_text" or "bash";
}

/// <summary>Terminal state of one accepted call.</summary>
public enum ToolStatus
{
    /// <summary>The tool returned its result.</summary>
    Completed,
    /// <summary>The operation failed and supplied a diagnostic.</summary>
    Failed,
    /// <summary>The execution service is unavailable. Stop dispatch until the host resolves the problem.</summary>
    Unavailable,
    /// <summary>A side effect may already have happened. Stop and verify before continuing.</summary>
    Uncertain,
    /// <summary>The operation observed cancellation while running.</summary>
    Cancelled,
    /// <summary>The turn stopped before this operation could start.</summary>
    Skipped,
    /// <summary>Invalid fields rejected the entire batch before dispatch.</summary>
    InvalidArguments
}

/// <summary>Validated visual payload returned by a tool for the immediate model request only.</summary>
public sealed class ToolImage(string mediaType, ReadOnlyMemory<byte> bytes, int width, int height, int estimatedTokens)
{
    /// <summary>MIME media type (image/png, image/jpeg or image/webp).</summary>
    public string MediaType { get; } = mediaType;

    /// <summary>Raw encoded image bytes.</summary>
    public ReadOnlyMemory<byte> Bytes { get; } = bytes;

    /// <summary>Image width in pixels.</summary>
    public int Width { get; } = width;

    /// <summary>Image height in pixels.</summary>
    public int Height { get; } = height;

    /// <summary>Local pixel-based token estimate used for input budgeting.</summary>
    public int EstimatedTokens { get; } = estimatedTokens;

    /// <summary>Local allowance per 32px tile plus the envelope. Providers report actual usage independently.</summary>
    public static int EstimateTokens(int width, int height)
    {
        return 128 + 2 * ((width + 31) / 32) * ((height + 31) / 32);
    }
}

/// <summary>Tool output or a diagnostic that can be sent to the model.</summary>
public sealed record ToolResult(ToolStatus Status, string Content)
{
    /// <summary>Validated visual payload used only for the immediate model request. Never persisted.</summary>
    [JsonIgnore]
    public ToolImage? Image { get; init; }
    /// <summary>Public sources and separate usage for an attempted or reused web lookup.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WebReceipt? Web { get; init; }

    /// <summary>Logical source of a skill or a page of one. Do not reuse this content across turns.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SkillSource { get; init; }

    /// <summary>Lookup key for this immutable, filtered output within the current turn.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? OutputId { get; init; }

    /// <summary>Host-generated provenance for a historical lookup in the measured request.</summary>
    [JsonIgnore]
    public string? RetrievalNote { get; init; }

    /// <summary>Typed observations used only during this turn. The serialized receipt remains authoritative.</summary>
    [JsonIgnore]
    public ToolObservation? Observation { get; init; }

    /// <summary>Optional shorter evidence for the model. The original receipt stays available for inspection.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompactContent { get; init; }

    /// <summary>Self-contained facts for later turns, where related calls may no longer be in context.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HistorySummary { get; init; }
}

/// <summary>The current turn and its already checkpointed batches. Never includes other turns or peers.</summary>
public sealed record ToolContext(Guid TurnId, ImmutableArray<AgentStep> History);

/// <summary>A binding error whose field and hint are fixed by the tool and safe to send to the model.</summary>
public sealed class ToolArgumentException(string field, string expected) : JsonException(expected)
{
    /// <summary>Public argument name, never an untrusted JSON path.</summary>
    public string Field { get; } = field;
}

/// <summary>An operation with validated arguments, ready for dispatch.</summary>
public delegate Task<ToolResult> ToolOperation(ToolCall call, CancellationToken cancellationToken);

/// <summary>Separates argument validation from execution so a whole batch can be validated first.</summary>
public interface IAgentTool
{
    /// <summary>Describes the tool in each model request.</summary>
    ToolDefinition Definition { get; }

    /// <summary>Bind the live turn scope and arguments without side effects. Only the returned operation may perform work.</summary>
    /// <exception cref="JsonException">The argument object is invalid for this tool.</exception>
    ToolOperation Prepare(ToolContext context, JsonElement arguments);
}
