using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Absolute turn and request budgets, and maximum silence during a model request.</summary>
public sealed record TimeLimits(int TurnSeconds = 1800, int RequestSeconds = 600, int IdleSeconds = 180)
{
    /// <summary>All three timers are finite and independent. The earliest limit wins.</summary>
    public void Validate()
    {
        if (TurnSeconds is < 1 or > 86400 || RequestSeconds is < 1 or > 86400 || IdleSeconds is < 1 or > 86400)
            throw new InvalidDataException("各项时限应在 1 到 86400 秒之间。");
    }
}

/// <summary>Reason for a cancellation or interrupted transport. Tool outcomes remain on individual exchanges.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StopReason>))]
public enum StopReason
{
    /// <summary>Stop button or CLI interrupt.</summary>
    User,
    /// <summary>The hosting process is stopping.</summary>
    HostShutdown,
    /// <summary>Total time including tools.</summary>
    TurnTimeout,
    /// <summary>One request exceeded its absolute budget.</summary>
    RequestTimeout,
    /// <summary>The stream stopped making progress.</summary>
    StreamIdle,
    /// <summary>The transport or provider reported a timeout.</summary>
    TransportTimeout,
    /// <summary>The transport ended prematurely.</summary>
    TransportFailure,
    /// <summary>A cancellation without a known local cause.</summary>
    UnknownCancellation
}

// These tokens only reach the model, never tools. The turn token also governs dispatch and cleanup.
internal sealed class ModelDeadline : IDisposable
{
    private readonly CancellationTokenSource _request;
    private readonly CancellationTokenSource _idle;
    private readonly CancellationTokenSource _linked;
    private readonly TimeSpan _silence;

    internal ModelDeadline(TimeLimits limits, TimeProvider clock, CancellationToken turn)
    {
        _silence = TimeSpan.FromSeconds(limits.IdleSeconds);
        _request = new(TimeSpan.FromSeconds(limits.RequestSeconds), clock);
        _idle = new(_silence, clock);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(turn, _request.Token, _idle.Token);
    }

    internal CancellationToken Token => _linked.Token;

    // If both timers fired before the stream unwound, prefer the absolute limit.
    internal StopReason Reason => _request.IsCancellationRequested ? StopReason.RequestTimeout
        : _idle.IsCancellationRequested ? StopReason.StreamIdle : StopReason.UnknownCancellation;

    internal void Observe(ModelEvent item)
    {
        if (item is TextDelta { Text.Length: > 0 } or ArgumentsDelta { Fragment.Length: > 0 } or
            CallStarted or CallCompleted or ReasoningProgress)
        {
            _idle.CancelAfter(_silence);
        }
    }

    public void Dispose()
    {
        _linked.Dispose();
        _idle.Dispose();
        _request.Dispose();
    }
}
