using System.Collections.Immutable;

namespace Formlight.Agent.Core;

/// <summary>Streams one model response at a time. Tool dispatch belongs to the loop.</summary>
public interface IModelClient
{
    /// <summary>End a successful stream with one <see cref="ResponseCompleted"/> event.</summary>
    IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken);
}

/// <summary>A one-based request number, the original question, available tools and previous steps of this turn.</summary>
public sealed record ModelRequest(
    int Number, string Prompt, ImmutableArray<ToolDefinition> Tools, ImmutableArray<AgentStep> History);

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
public sealed record ResponseCompleted : ModelEvent;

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
public sealed record AgentStep(string Text, ImmutableArray<ToolExchange> Exchanges);

/// <summary>Pairs a tool's result with the exact request that produced it.</summary>
public sealed record ToolExchange(ToolCall Call, ToolResult Result);
