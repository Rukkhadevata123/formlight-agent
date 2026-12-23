using System.Collections.Immutable;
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
    public sealed record Patch(bool Preview) : ToolObservation;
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

// Keep only per-turn comparison keys. Neither dispatch IDs nor generated call IDs indicate progress.
internal sealed class TurnProgress(int repeatLimit)
{
    private readonly HashSet<ToolObservation> _seen = [];
    private readonly Dictionary<(string Directory, string Command), int?> _checks = [];
    private int _previews, _commits, _skipped, _repeats;
    private int? _lastExit;

    internal TurnEvidence Evidence => new(_previews, _commits, _checks.Values.Count(code => code == 0),
        _checks.Values.Count(code => code is not null and not 0), _checks.Values.Count(code => code is null),
        _skipped, _repeats, _lastExit)
    { RepeatLimit = repeatLimit };

    internal void ResetRepetition()
    {
        _seen.Clear();
        _repeats = 0;
    }

    internal void Observe(ImmutableArray<ToolExchange> batch)
    {
        if (batch.IsEmpty)
            return;
        var repeated = true;
        var rejected = batch.Any(e => e.Result.Status == ToolStatus.InvalidArguments);
        foreach (var (_, result) in batch)
        {
            if (result.Status == ToolStatus.Skipped)
                _skipped++;
            switch (result.Observation)
            {
                case ToolObservation.Invalid error:
                    repeated &= !_seen.Add(error);
                    break;
                case null when rejected && result.Status == ToolStatus.Skipped:
                    break;
                case ToolObservation.Read read:
                    repeated &= !_seen.Add(read);
                    break;
                case ToolObservation.Command command:
                    // Failed builds often print a different elapsed time on each invocation.
                    var key = command is { Verify: true, ExitCode: not null and not 0 }
                        ? command with { ResultHash = 0 } : command;
                    repeated &= !_seen.Add(key);
                    _lastExit = command.ExitCode;
                    if (command.Verify)
                        _checks[(command.Directory, command.Text)] = command.ExitCode;
                    break;
                case ToolObservation.Patch { Preview: true }:
                    _previews++;
                    repeated = false;
                    break;
                case ToolObservation.Patch:
                    _commits++;
                    _lastExit = null;
                    ResetRepetition();
                    foreach (var check in _checks.Keys)
                        _checks[check] = null;
                    repeated = false;
                    break;
                default:
                    repeated = false;
                    break;
            }
        }
        _repeats = repeated ? _repeats + 1 : 0;
    }
}
