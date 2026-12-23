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
    /// <summary>Waiting after a rate-limit refusal and before consuming another request.</summary>
    RetryWait,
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
    Cancelling,
    /// <summary>The main result and queue are sealed while the host samples local changes.</summary>
    InspectingChanges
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
