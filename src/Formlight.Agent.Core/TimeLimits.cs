using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Absolute turn and request budgets, and maximum silence during a model request.</summary>
public sealed record TimeLimits(int TurnSeconds = 1800, int RequestSeconds = 600, int IdleSeconds = 180)
{
    /// <summary>Zero disables retries. At most one known pre-send failure or pre-stream 429 is retried per turn.</summary>
    public int MaxRateLimitWaitSeconds { get; init; }

    /// <summary>All three timers are finite and independent. The earliest limit wins.</summary>
    public void Validate()
    {
        if (TurnSeconds is < 1 or > 86400 || RequestSeconds is < 1 or > 86400 || IdleSeconds is < 1 or > 86400)
            throw new InvalidDataException("各项时限应在 1 到 86400 秒之间。");
        if (MaxRateLimitWaitSeconds is < 0 or > 300)
            throw new InvalidDataException("限流等待上限应在 0 到 300 秒之间。");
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
    /// <summary>The service refused admission with HTTP 429.</summary>
    RateLimited,
    /// <summary>HTTP rejection or an explicit service failure event.</summary>
    ProviderFailure,
    /// <summary>The stream closed before a terminal message.</summary>
    IncompleteStream,
    /// <summary>The provider finished with an incomplete response.</summary>
    IncompleteResponse,
    /// <summary>A cancellation without a known local cause.</summary>
    UnknownCancellation
}

/// <summary>Only the HTTP status and retry hint cross the provider boundary. No response body.</summary>
public sealed class ModelHttpException(int status, TimeSpan? retryAfter = null)
    : IOException($"Model request failed (HTTP {status}).")
{
    /// <summary>Provider HTTP status code.</summary>
    public int Status => status;

    /// <summary>Minimum delay requested by the service.</summary>
    public TimeSpan? RetryAfter => retryAfter;
}
