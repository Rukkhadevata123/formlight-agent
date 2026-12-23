namespace Formlight.Agent.Core.Loop;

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
            _stopped = null;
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
