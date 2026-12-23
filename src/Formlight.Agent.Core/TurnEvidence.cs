using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Facts supplied by tools, independent of their wire formats and of the model's claims.</summary>
public abstract record ToolObservation
{
    /// <summary>Safe rejection signature. Provider IDs and invalid values do not establish progress.</summary>
    public sealed record Invalid(string Tool, string Field) : ToolObservation;

    /// <summary>A file range and the observed result, excluding the unique dispatch ID.</summary>
    public sealed record Read(string Path, int Start, int? End, int ResultHash) : ToolObservation;

    /// <summary>A foreground command. Only an explicitly marked check contributes to verification counts.</summary>
    public sealed record Command(string Text, string Directory, bool Verify, int? ExitCode, int ResultHash) : ToolObservation;

    /// <summary>A successful preview or a confirmed patch write.</summary>
    public sealed record Patch(bool Preview) : ToolObservation
    {
        /// <summary>Local receipt to recheck after all calls have drained.</summary>
        public Guid? VerifiedChange { get; init; }
    }
}

/// <summary>What was observed in this turn. Even a passing check covers only the command the model selected.</summary>
public sealed record TurnEvidence(int Previews, int Commits, int Passed, int Failed, int Pending, int Skipped,
    int RepeatedBatches, int? LastExitCode)
{
    /// <summary>Number of successive unchanged batches allowed after the original attempt.</summary>
    public int RepeatLimit { get; init; } = HarnessPolicy.Default.RepeatLimit;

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
