using System.Collections.Immutable;

namespace Formlight.Agent.Core.Loop;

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
