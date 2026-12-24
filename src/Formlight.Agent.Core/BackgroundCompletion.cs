namespace Formlight.Agent.Core;

/// <summary>Durable metadata of a completed background operation, not a command or execution grant.</summary>
public sealed record BackgroundCompletion(Guid JobId, Guid OperationId, Guid OriginTurn, string Outcome, string? Cleanup, int? ExitCode)
{
    /// <summary>The request that first included this event in the current turn.</summary>
    public int? DeliveredRequest { get; init; }
}
