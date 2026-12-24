namespace Formlight.Agent.Core.Loop;

internal sealed class TurnMeasurements(int limit, ConversationTurn? turn, bool record, TimeProvider clock,
    Action<RequestActivity>? activity)
{
    internal ActivityMonitor Activity { get; } = new(clock, limit, activity);
    private readonly TurnRecorder? _recorder = record ? new() : null;
    private readonly long _started = clock.GetTimestamp();
    private long _requestStarted;
    private TurnDiagnostics _metrics = new(limit, []);

    internal void StartRequest()
    {
        _recorder?.Start(_metrics.Requests.Length + 1);
        _requestStarted = clock.GetTimestamp();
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
            ResponseFailed result when !current.ResponseReceived => Received(current, result.Report, result.Usage),
            _ => current
        };
        if (current.FirstProgressMs is null && ModelDeadline.IsProgress(update))
            next = next with { FirstProgressMs = RequestMs() };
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

    internal void RejectHttp(int status)
    {
        Update(_metrics.Requests[^1] with { HttpStatus = status });
    }

    internal bool CanRetry => _metrics.Retry is null && _metrics.Requests[^1] is
    {
        TransportStarted: true, FirstProgressMs: null, Usage: null, ResponseReceived: false, Input.Compaction: null
    };

    internal bool CanRetryBeforeSend => _metrics.Retry is null && _metrics.Requests[^1] is
    {
        TransportStarted: false, FirstProgressMs: null, Usage: null, ResponseReceived: false, Input: null or { Compaction: null }
    };

    internal async Task<bool> WaitForRetryAsync(int seconds, CancellationToken token, string kind = "rate-limit")
    {
        var started = clock.GetTimestamp();
        var wait = new RateLimitWait(_metrics.Requests.Length, seconds, 0) { Kind = kind };
        _metrics = _metrics with { Retry = wait };
        turn?.Observe(_metrics);
        try
        {
            var delay = Task.Delay(TimeSpan.FromSeconds(seconds), clock, token);
            Activity.Move(RequestPhase.RetryWait);
            await delay;
            return !token.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _metrics = _metrics with { Retry = wait with { WaitedMs = (long)clock.GetElapsedTime(started).TotalMilliseconds } };
            turn?.Observe(_metrics);
        }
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
        return (long)clock.GetElapsedTime(_requestStarted).TotalMilliseconds;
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
            Diagnostics = _metrics with { DurationMs = (long)clock.GetElapsedTime(_started).TotalMilliseconds },
            Recording = _recorder?.Finish()
        };
    }
}
