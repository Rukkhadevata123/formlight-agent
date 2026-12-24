using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>A durable model question and its single user resolution, never an execution grant.</summary>
public sealed record HumanQuestion(Guid Id, Guid OriginTurn, string CallId, string Text,
    ImmutableArray<string> Options, bool Blocking)
{
    /// <summary>Null until the user answers or cancels.</summary>
    public string? Answer { get; init; }
    /// <summary>Cancellation is distinct from stopping the whole turn.</summary>
    public bool Cancelled { get; init; }
    /// <summary>Request which first received this resolution in the current turn.</summary>
    public int? DeliveredRequest { get; init; }
    /// <summary>Whether a user decision is outstanding.</summary>
    [JsonIgnore]
    public bool Pending => Answer is null && !Cancelled;

    /// <summary>Validate bounded choice labels and free-form questions.</summary>
    public static void Validate(string text, ImmutableArray<string> options)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024 || options.IsDefault ||
            options.Length > 6 || options.Any(o => string.IsNullOrWhiteSpace(o) || o.Length > 200) ||
            options.Distinct(StringComparer.Ordinal).Count() != options.Length)
        {
            throw new InvalidDataException("Invalid question or options.");
        }
    }

    /// <summary>Resolve an immutable question exactly once.</summary>
    public HumanQuestion Resolve(string? answer)
    {
        return !Pending || answer is not null && (string.IsNullOrWhiteSpace(answer) || answer.Length > 2048 ||
            !Options.IsEmpty && !Options.Contains(answer, StringComparer.Ordinal))
            ? throw new InvalidDataException("Question already resolved or invalid answer.")
            : this with { Answer = answer, Cancelled = answer is null };
    }
}
