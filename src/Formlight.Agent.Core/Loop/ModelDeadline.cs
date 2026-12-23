namespace Formlight.Agent.Core.Loop;

// These tokens only reach the model, never tools. The turn token also governs dispatch and cleanup.
internal sealed class ModelDeadline : IDisposable
{
    private readonly CancellationToken _turn;
    private readonly CancellationTokenSource _request;
    private readonly CancellationTokenSource _idle;
    private readonly CancellationTokenSource _linked;
    private readonly CancellationTokenRegistration _onRequest;
    private readonly CancellationTokenRegistration _onIdle;
    private int _first = -1;
    private readonly TimeSpan _silence;

    internal ModelDeadline(TimeLimits limits, TimeProvider clock, CancellationToken turn)
    {
        _turn = turn;
        _silence = TimeSpan.FromSeconds(limits.IdleSeconds);
        _request = new(TimeSpan.FromSeconds(limits.RequestSeconds), clock);
        _idle = new(Timeout.InfiniteTimeSpan, clock);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(turn);
        _onRequest = _request.Token.Register(() => Expire(StopReason.RequestTimeout));
        _onIdle = _idle.Token.Register(() => Expire(StopReason.StreamIdle));

        // The provider can take time to unwind after cancellation. Capture the trigger now.
        void Expire(StopReason reason)
        {
            if (!_turn.IsCancellationRequested && Interlocked.CompareExchange(ref _first, (int)reason, -1) == -1)
                _ = _linked.CancelAsync();
        }
    }

    internal CancellationToken Token => _linked.Token;

    internal StopReason? Reason => Volatile.Read(ref _first) is >= 0 and var first ? (StopReason)first : null;

    internal void ThrowIfCancelled()
    {
        // CancelAsync marks the turn before its registration propagates to the linked model token.
        _turn.ThrowIfCancellationRequested();
        Token.ThrowIfCancellationRequested();
    }

    internal void Observe(ModelEvent item)
    {
        if (item is RequestSending || IsProgress(item))
            _idle.CancelAfter(_silence);
    }

    internal static bool IsProgress(ModelEvent item)
    {
        return item is TextDelta { Text.Length: > 0 } or ArgumentsDelta { Fragment.Length: > 0 } or
            CallStarted or CallCompleted or ReasoningProgress or ResponseCompleted or ResponseIncomplete or ResponseFailed;
    }

    public void Dispose()
    {
        _onRequest.Dispose();
        _onIdle.Dispose();
        _linked.Dispose();
        _idle.Dispose();
        _request.Dispose();
    }
}
