using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Facts supplied by tools, independent of their wire formats and of the model's claims.</summary>
public abstract record ToolObservation
{
    /// <summary>Safe rejection signature. Provider IDs and invalid values do not establish progress.</summary>
    public sealed record Invalid(string Tool, string Field) : ToolObservation;

    /// <summary>A file range and the observed result, excluding the unique dispatch ID.</summary>
    public sealed record Read(string Path, int Start, int? End, int ResultHash) : ToolObservation;

    /// <summary>A workspace image read with its content digest, excluding raw bytes and call ID.</summary>
    public sealed record Image(string Path, string? Sha256, int ResultHash) : ToolObservation;

    /// <summary>Normalized query and results, independent of the call ID and JSON field order.</summary>
    public sealed record Search(int QueryHash, int ResultHash) : ToolObservation;

    /// <summary>Half-open UTF-16 range in an immutable, filtered output from this turn.</summary>
    public sealed record Page(Guid OutputId, string Field, int Start, int End) : ToolObservation;

    /// <summary>A foreground command. Only an explicitly marked check contributes to verification counts.</summary>
    public sealed record Command(string Text, string Directory, bool Verify, int? ExitCode, int ResultHash) : ToolObservation;

    /// <summary>Durably published goal version, unchanged for identical updates.</summary>
    public sealed record Plan(Guid Version) : ToolObservation;

    /// <summary>A successful preview or a confirmed patch write.</summary>
    public sealed record Patch(bool Preview) : ToolObservation
    {
        /// <summary>Local receipt to recheck after all calls have drained.</summary>
        public Guid? VerifiedChange { get; init; }
    }
}

/// <summary>Why the loop reserved a tool-free answer. This does not grade the task.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AnswerReason>))]
public enum AnswerReason
{
    /// <summary>Only one model request remains.</summary>
    Budget,
    /// <summary>The user explicitly requested a report.</summary>
    User,
    /// <summary>Successive batches produced no new observations.</summary>
    Repetition
}

/// <summary>What was observed in this turn. Even a passing check covers only the command the model selected.</summary>
public sealed record TurnEvidence(int Previews, int Commits, int Passed, int Failed, int Pending, int Skipped,
    int RepeatedBatches, int? LastExitCode)
{
    /// <summary>Number of successive unchanged batches allowed after the original attempt.</summary>
    public int RepeatLimit { get; init; } = HarnessPolicy.Default.RepeatLimit;

    /// <summary>Set only when entering a reserved answer request.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnswerReason? AnswerOnly { get; init; }

    /// <summary>Distinct observations in the most recent batch, independent of task coverage.</summary>
    public int NewResults { get; init; }

    /// <summary>Repeated observations in the same batch.</summary>
    public int RepeatedResults { get; init; }

    /// <summary>A preview may still need a separate commit and verification.</summary>
    public bool PendingPreview { get; init; }

    /// <summary>Whether the repetition budget has been exhausted.</summary>
    [JsonIgnore]
    public bool Stalled => RepeatedBatches >= RepeatLimit;

    /// <summary>Number of distinct commands marked for verification in the turn.</summary>
    [JsonIgnore]
    public int Checks => Passed + Failed + Pending;

    /// <summary>Brief factual summary for model instructions and CLI diagnostics. Includes no tool text.</summary>
    public string Summary()
    {
        var changes = Commits > 0 ? $"confirmed patch commits: {Commits}" :
            Previews > 0 ? "preview only (no confirmed commit)" : "no confirmed patch commits";
        var checks = Checks == 0 ? "no verification marked" :
            $"{Passed} passed, {Failed} failed, {Pending} pending";
        return $"{changes}, {checks}, skipped calls: {Skipped}";
    }
}
