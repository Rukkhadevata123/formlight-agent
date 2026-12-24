using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Origin of a serialized request section. Provider-only items are counted but never displayed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InputSource>))]
public enum InputSource
{
    /// <summary>Fixed mode instructions.</summary>
    Instructions,
    /// <summary>Function definitions.</summary>
    Tools,
    /// <summary>Project guidance, when installed.</summary>
    Project,
    /// <summary>Bounded prior conversation.</summary>
    History,
    /// <summary>Current user task.</summary>
    Prompt,
    /// <summary>In-turn correction.</summary>
    Correction,
    /// <summary>Function results or standalone summary evidence.</summary>
    Evidence,
    /// <summary>Previous response messages or calls.</summary>
    Continuation,
    /// <summary>Opaque provider state.</summary>
    Private,
    /// <summary>Transient per-request progress and budget.</summary>
    Budget,
    /// <summary>User-selected source text.</summary>
    Source,
    /// <summary>Image input, accounted for by dimensions.</summary>
    Image,
    /// <summary>Explicit conversation excerpt or temporary question context.</summary>
    Quote,
    /// <summary>Explicitly saved user preference or fact.</summary>
    Memory
}

/// <summary>One measured input item, including its envelope and any known omissions.</summary>
public sealed record InputPart(InputSource Source, int Tokens, string? Note = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Origin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TurnLocation? Location = null);

/// <summary>Opt-in text fragment addressed by its index in the measured input.</summary>
public sealed record InputExcerpt(int Index, string Text);

/// <summary>A half-open UTF-16 interval of a filtered diff present in the outbound request.</summary>
public sealed record DiffRange(Guid OutputId, int Start, int End, int Total);

/// <summary>Counts from the serialized input, including envelopes. No raw request or provider state.</summary>
public sealed record RequestPrepared(int Instructions, int Tools, int ToolOutputs, int Messages,
    int InputLimit, int OutputLimit, string? Effort) : ModelEvent
{
    /// <summary>Single request estimate, independent of previously billed tokens.</summary>
    public int EstimatedTokens => Instructions + Tools + ToolOutputs + Messages;

    /// <summary>Actual deployment and model for the request, including independent summaries.</summary>
    public string? ModelLabel { get; init; }

    /// <summary>In wire order. Older requests contain only the aggregate counts.</summary>
    public ImmutableArray<InputPart> Parts { get; init; } = [];

    /// <summary>Newly supplied diff slices, excluding repeats from the provider continuation.</summary>
    public ImmutableArray<DiffRange> Diffs { get; init; } = [];

    /// <summary>Proposed context replacement. Only an accepted step can publish it.</summary>
    [JsonIgnore]
    public ContextCheckpoint? Compaction { get; init; }

    /// <summary>Transient handoff to the turn recorder. Never store as ordinary diagnostics.</summary>
    [JsonIgnore]
    public ImmutableArray<InputExcerpt> Excerpts { get; init; } = [];
}

/// <summary>Only explicitly published, displayable provider fields. Not used for continuation.</summary>
public sealed record ProviderReport(string? Effort, string? Summary, string? PublicText, bool Truncated);

/// <summary>Measured from preparation to end of stream, excluding dispatch of the resulting tools.</summary>
public sealed record RequestDiagnostics(RequestPrepared? Input = null, ProviderReport? Report = null,
    long? DurationMs = null, long? FirstTextMs = null)
{
    /// <summary>Transport handoff, independent of response or charge confirmation.</summary>
    public bool TransportStarted { get; init; }

    /// <summary>HTTP failure code when the provider refused this request.</summary>
    public int? HttpStatus { get; init; }

    /// <summary>Preparation to first non-empty text, reasoning, call or terminal event.</summary>
    public long? FirstProgressMs { get; init; }

    /// <summary>First terminal event received, even if the stream subsequently fails validation.</summary>
    public bool ResponseReceived { get; init; }

    /// <summary>Server usage including the price at response time, when known.</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>Null if tool validation was not reached or no batch was proposed.</summary>
    public bool? BatchAccepted { get; init; }

    /// <summary>Operations started after validation and the dispatch checkpoint.</summary>
    public int Dispatched { get; init; }

    /// <summary>The phase in progress when the request was interrupted or rejected.</summary>
    public InterruptedPhase? Interrupted { get; init; }
}

/// <summary>One request entry per attempted model step, including failed or incomplete requests.</summary>
public sealed record TurnDiagnostics(int Limit, ImmutableArray<RequestDiagnostics> Requests, long? DurationMs = null)
{
    /// <summary>One rejected attempt may create a gap between request numbers and accepted steps.</summary>
    public RateLimitWait? Retry { get; init; }
}

/// <summary>A wait between attempts, including time spent waiting before cancellation.</summary>
public sealed record RateLimitWait(int AfterRequest, int DelaySeconds, long WaitedMs)
{
    /// <summary>Reason for the one bounded retry; old records represent HTTP 429.</summary>
    public string Kind { get; init; } = "rate-limit";
}
