using System.Collections.Immutable;
using System.Diagnostics;

namespace Formlight.Agent.Core;

/// <summary>Counts from the serialized input, including envelopes. No raw request or provider state.</summary>
public sealed record RequestPrepared(int Instructions, int Tools, int ToolOutputs, int Messages,
    int InputLimit, int OutputLimit, string? Effort) : ModelEvent
{
    /// <summary>Single request estimate, independent of previously billed tokens.</summary>
    public int EstimatedTokens => Instructions + Tools + ToolOutputs + Messages;
}

/// <summary>Only explicitly published, displayable provider fields. Not used for continuation.</summary>
public sealed record ProviderReport(string? Effort, string? Summary, string? PublicText, bool Truncated);

/// <summary>Measured from preparation to end of stream, excluding dispatch of the resulting tools.</summary>
public sealed record RequestDiagnostics(RequestPrepared? Input = null, ProviderReport? Report = null,
    long? DurationMs = null, long? FirstTextMs = null);

/// <summary>One request entry per attempted model step, including failed or incomplete requests.</summary>
public sealed record TurnDiagnostics(int Limit, ImmutableArray<RequestDiagnostics> Requests, long? DurationMs = null);

internal sealed class TurnMeasurements(int limit, ConversationTurn? turn)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _requestStarted;
    private TurnDiagnostics _metrics = new(limit, []);

    internal void StartRequest()
    {
        _requestStarted = Stopwatch.GetTimestamp();
        _metrics = _metrics with { Requests = _metrics.Requests.Add(new()) };
        turn?.Observe(_metrics);
    }

    internal void Observe(ModelEvent update)
    {
        var current = _metrics.Requests[^1];
        var next = update switch
        {
            RequestPrepared input => current with { Input = input },
            TextDelta { Text.Length: > 0 } when current.FirstTextMs is null => current with { FirstTextMs = RequestMs() },
            ResponseCompleted result => current with { Report = result.Report, DurationMs = RequestMs() },
            ResponseIncomplete result => current with { Report = result.Report, DurationMs = RequestMs() },
            _ => current
        };
        if (!ReferenceEquals(next, current))
            Update(next);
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
        if (_metrics.Requests.LastOrDefault() is { DurationMs: null } last)
            Update(last with { DurationMs = RequestMs() });
        return result with { Diagnostics = _metrics with { DurationMs = (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds } };
    }
}
