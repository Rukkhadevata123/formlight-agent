using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Transient progress. No provider text, tool arguments or workspace contents.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RequestPhase>))]
public enum RequestPhase
{
    /// <summary>Preparing the model input.</summary>
    Preparing,
    /// <summary>Waiting for the first meaningful provider event.</summary>
    Waiting,
    /// <summary>Provider indicates progress without exposing the underlying reasoning.</summary>
    Reasoning,
    /// <summary>Receiving answer text.</summary>
    Writing,
    /// <summary>Receiving tool arguments.</summary>
    Arguments,
    /// <summary>Received completion, waiting for end of stream.</summary>
    Draining,
    /// <summary>Checking the entire batch before granting any dispatch.</summary>
    Validating,
    /// <summary>Executing a confirmed operation.</summary>
    Executing,
    /// <summary>Publishing a durable checkpoint.</summary>
    Saving,
    /// <summary>Waiting for cancellation to unwind.</summary>
    Cancelling
}

/// <summary>Monotonic timestamps are meaningful only in the current live host.</summary>
public sealed record RequestActivity(int Number, int Limit, RequestPhase Phase, long Started, long? LastEvent, TimeProvider Clock)
{
    /// <summary>Time spent in this phase so far.</summary>
    public long ElapsedMs => (long)Clock.GetElapsedTime(Started).TotalMilliseconds;

    /// <summary>Time since the last meaningful event in the active request.</summary>
    public long? SinceEventMs => LastEvent is { } tick ? (long)Clock.GetElapsedTime(tick).TotalMilliseconds : null;
}

/// <summary>Elapsed durations at interruption. Monotonic timestamps never enter the history file.</summary>
public sealed record InterruptedPhase(RequestPhase Phase, long ElapsedMs, long? SinceEventMs);

// Publish state transitions immediately. A token stream only needs periodic liveness updates.
internal sealed class ActivityMonitor(TimeProvider clock, int limit, Action<RequestActivity>? publish)
{
    private readonly Lock _gate = new();
    private RequestActivity? _latest;
    private long _published;
    private long? _lastEvent;
    private InterruptedPhase? _stopped;

    internal InterruptedPhase? AtStop()
    {
        lock (_gate)
        {
            return _stopped ?? (_latest is { } item ? Interrupted(item) : null);
        }
    }

    private InterruptedPhase Interrupted(RequestActivity item)
    {
        return new(item.Phase, item.ElapsedMs, _lastEvent is { } tick ? (long)clock.GetElapsedTime(tick).TotalMilliseconds : null);
    }

    internal void Start(int number)
    {
        lock (_gate)
        {
            _lastEvent = null;
            _published = clock.GetTimestamp();
            _latest = new(number, limit, RequestPhase.Preparing, _published, null, clock);
            publish?.Invoke(_latest);
        }
    }

    internal void Move(RequestPhase phase, bool received = false)
    {
        lock (_gate)
        {
            if (_latest is not { } current || current.Phase == RequestPhase.Cancelling)
                return;
            if (phase == RequestPhase.Cancelling)
                _stopped = Interrupted(current);
            var now = clock.GetTimestamp();
            if (received)
                _lastEvent = now;
            if (phase == current.Phase && clock.GetElapsedTime(_published, now) < TimeSpan.FromMilliseconds(250))
                return;
            _published = now;
            _latest = current with
            {
                Phase = phase,
                Started = phase == current.Phase ? current.Started : now,
                LastEvent = _lastEvent
            };
            publish?.Invoke(_latest);
        }
    }

    internal void Observe(ModelEvent item)
    {
        switch (item)
        {
            case RequestSending: Move(RequestPhase.Waiting); break;
            case ReasoningProgress: Move(RequestPhase.Reasoning, true); break;
            case TextDelta { Text.Length: > 0 }: Move(RequestPhase.Writing, true); break;
            case ArgumentsDelta { Fragment.Length: > 0 } or CallStarted or CallCompleted:
                Move(RequestPhase.Arguments, true);
                break;
            case ResponseCompleted: Move(RequestPhase.Draining, true); break;
        }
    }
}
