using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Model-reported progress, not proof of verification.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlanStepStatus>))]
public enum PlanStepStatus
{
    /// <summary>Not started.</summary>
    Pending,
    /// <summary>Currently being attempted.</summary>
    InProgress,
    /// <summary>Reported complete by the model.</summary>
    Completed,
    /// <summary>Waiting on an explicit blocker.</summary>
    Blocked
}

/// <summary>Stable step identity and current report.</summary>
public sealed record PlanStep(string Id, string Description, PlanStepStatus Status, string? Note = null);

/// <summary>Host-controlled goal lifecycle.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PlanStatus>))]
public enum PlanStatus
{
    /// <summary>Awaiting user confirmation.</summary>
    Draft,
    /// <summary>Approved for an individual editing turn.</summary>
    Active,
    /// <summary>Not executing; requires explicit confirmation to resume.</summary>
    Paused,
    /// <summary>Discarded by the user.</summary>
    Cleared
}

/// <summary>Durable conversation goal bound to a verified workspace.</summary>
public sealed record TaskPlan(Guid Version, WorkspaceBinding Scope, string Goal, string Acceptance,
    ImmutableArray<PlanStep> Steps, PlanStatus Status, int RemainingRequests)
{
    /// <summary>Total request allowance across explicit continuations.</summary>
    public const int DefaultBudget = 96;

    /// <summary>Last observed reason the goal stopped, not a model success claim.</summary>
    public string? Stop { get; init; }

    /// <summary>Validate the complete checklist before changing state.</summary>
    public static void Validate(string goal, string acceptance, ImmutableArray<PlanStep> steps)
    {
        if (string.IsNullOrWhiteSpace(goal) || goal.Length > 512 ||
            string.IsNullOrWhiteSpace(acceptance) || acceptance.Length > 1024 ||
            steps.IsDefaultOrEmpty || steps.Length > 16 ||
            steps.Any(s => s is null || string.IsNullOrWhiteSpace(s.Id) || s.Id.Length > 40 ||
                !s.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
                string.IsNullOrWhiteSpace(s.Description) || s.Description.Length > 512 ||
                !Enum.IsDefined(s.Status) || s.Note?.Length > 512 ||
                s.Status == PlanStepStatus.Blocked && string.IsNullOrWhiteSpace(s.Note)) ||
            steps.Sum(s => s.Description.Length + (s.Note?.Length ?? 0)) + goal.Length + acceptance.Length > 8192 ||
            steps.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != steps.Length ||
            steps.Count(s => s.Status == PlanStepStatus.InProgress) > 1)
        {
            throw new InvalidDataException("Invalid checklist: unique IDs, bounded text, one active step, and reasons for blocked steps required.");
        }
    }

    /// <summary>Confirm physical identity and Git reference rather than the directory name alone.</summary>
    public bool Matches(WorkspaceBinding target)
    {
        return Scope == target && Scope.DirectoryId is not null;
    }
}
