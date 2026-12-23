using System.Collections.Immutable;
using System.Diagnostics;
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Origin = null);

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
public sealed record TurnDiagnostics(int Limit, ImmutableArray<RequestDiagnostics> Requests, long? DurationMs = null);

internal sealed class TurnMeasurements(int limit, ConversationTurn? turn, bool record, TimeProvider clock,
    Action<RequestActivity>? activity)
{
    internal ActivityMonitor Activity { get; } = new(clock, limit, activity);
    private readonly TurnRecorder? _recorder = record ? new() : null;
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _requestStarted;
    private TurnDiagnostics _metrics = new(limit, []);

    internal void StartRequest()
    {
        _recorder?.Start(_metrics.Requests.Length + 1);
        _requestStarted = Stopwatch.GetTimestamp();
        _metrics = _metrics with { Requests = _metrics.Requests.Add(new()) };
        turn?.Observe(_metrics);
    }

    internal void Observe(ModelEvent update)
    {
        _recorder?.Observe(update);
        var current = _metrics.Requests[^1];
        var next = update switch
        {
            UsageReported report when !current.ResponseReceived && current.Usage is null => current with { Usage = report.Usage },
            RequestSending => current with { TransportStarted = true },
            RequestPrepared input => current with { Input = input with { Excerpts = [] } },
            TextDelta { Text.Length: > 0 } when current.FirstTextMs is null => current with { FirstTextMs = RequestMs() },
            ResponseCompleted result when !current.ResponseReceived => Received(current, result.Report, result.Usage),
            ResponseIncomplete result when !current.ResponseReceived => Received(current, result.Report, result.Usage),
            _ => current
        };
        if (!ReferenceEquals(next, current))
            Update(next);
    }

    private static RequestDiagnostics Received(RequestDiagnostics current, ProviderReport? report, TokenUsage? usage)
    {
        return current with { ResponseReceived = true, Report = report, Usage = current.Usage ?? usage };
    }

    internal void EndStream()
    {
        var current = _metrics.Requests[^1];
        Update(current with { DurationMs = RequestMs() });
    }

    internal void ValidateBatch(bool accepted)
    {
        Update(_metrics.Requests[^1] with { BatchAccepted = accepted });
    }

    internal void Dispatch()
    {
        var current = _metrics.Requests[^1];
        Update(current with { Dispatched = current.Dispatched + 1 });
    }

    internal void ObserveResults(AgentStep step)
    {
        _recorder?.ObserveResults(step);
    }

    private long RequestMs()
    {
        return (long)Stopwatch.GetElapsedTime(_requestStarted).TotalMilliseconds;
    }

    private void Update(RequestDiagnostics request)
    {
        var requests = _metrics.Requests;
        _metrics = _metrics with { Requests = requests.SetItem(requests.Length - 1, request) };
        turn?.Observe(_metrics);
    }

    internal TurnResult Finish(TurnResult result)
    {
        if (result.Status is TurnStatus.Cancelled or TurnStatus.Interrupted or TurnStatus.InvalidResponse &&
            _metrics.Requests.LastOrDefault() is { } last)
        {
            Update(last with { Interrupted = Activity.AtStop() });
        }
        return result with
        {
            Diagnostics = _metrics with { DurationMs = (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds },
            Recording = _recorder?.Finish()
        };
    }
}
