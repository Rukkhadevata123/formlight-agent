using System.Collections.Immutable;

namespace Formlight.Agent.Core;

/// <summary>Streams one model response at a time. Tool dispatch belongs to the loop.</summary>
public interface IModelClient
{
    /// <summary>End a successful stream with one <see cref="ResponseCompleted"/> event.</summary>
    IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken);
}

/// <summary>One model request. RemainingRequests counts further requests available after this one.</summary>
public sealed record ModelRequest(
    int Number, string Prompt, ImmutableArray<ToolDefinition> Tools, ImmutableArray<AgentStep> History,
    int RemainingRequests, ModelContinuation? Continuation = null)
{
    /// <summary>Bounded, untrusted evidence from earlier turns in the selected conversation.</summary>
    public string PriorContext { get; init; } = "";

    /// <summary>Host instructions received during this turn, ordered by delivery request.</summary>
    public ImmutableArray<TurnInstruction> Instructions { get; init; } = [];
}

/// <summary>Opaque state returned only to the same model on its next request in this turn.</summary>
public abstract class ModelContinuation;

/// <summary>Token counts reported by the provider for one response.</summary>
public sealed record TokenUsage(int Input, int Output);

/// <summary>A provider-independent part of a single streamed response.</summary>
public abstract record ModelEvent;

/// <summary>More assistant text.</summary>
public sealed record TextDelta(string Text) : ModelEvent;

/// <summary>Starts a call. Its ID must be unique within this response.</summary>
public sealed record CallStarted(string Id, string Name) : ModelEvent;

/// <summary>Appends part of the JSON argument object to the identified call.</summary>
public sealed record ArgumentsDelta(string Id, string Fragment) : ModelEvent;

/// <summary>Closes one call without authorizing dispatch of the batch.</summary>
public sealed record CallCompleted(string Id) : ModelEvent;

/// <summary>Signals that the whole response completed successfully.</summary>
public sealed record ResponseCompleted(TokenUsage? Usage = null, ModelContinuation? Continuation = null) : ModelEvent;

/// <summary>Why the loop stopped.</summary>
public enum TurnStatus
{
    /// <summary>The model finished with no further tool calls.</summary>
    Completed,
    /// <summary>The stream ended without confirmation or failed during transport.</summary>
    Interrupted,
    /// <summary>A malformed response or invalid batch was rejected before dispatch.</summary>
    InvalidResponse,
    /// <summary>The caller cancelled the turn.</summary>
    Cancelled,
    /// <summary>The last permitted request produced more calls.</summary>
    RequestLimit
}

/// <summary>The terminal request number and accepted steps, including any individual tool failures.</summary>
public sealed record TurnResult(
    TurnStatus Status, int RequestNumber, ImmutableArray<AgentStep> Steps, string? Error = null);

/// <summary>Assistant text and all accepted calls in their original start order.</summary>
public sealed record AgentStep(string Text, ImmutableArray<ToolExchange> Exchanges, TokenUsage? Usage = null);

/// <summary>Pairs a tool's result with the exact request that produced it.</summary>
public sealed record ToolExchange(ToolCall Call, ToolResult Result);
