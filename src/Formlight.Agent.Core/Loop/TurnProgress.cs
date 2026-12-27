namespace Formlight.Agent.Core.Loop;

// Keep only per-turn comparison keys. Neither dispatch IDs nor generated call IDs indicate progress.
internal sealed class TurnProgress(int repeatLimit)
{
    private readonly HashSet<ToolObservation> _seen = [];
    private readonly Dictionary<(string Directory, string Command), int?> _checks = [];
    private int _previews, _commits, _skipped, _repeats;
    private int? _lastExit;
    private int _newResults, _repeatedResults;
    private bool _preview;

    internal AnswerReason? AnswerOnly { get; set; }
    internal bool Stalled => _repeats >= repeatLimit;

    internal TurnEvidence Evidence => new(_previews, _commits, _checks.Values.Count(code => code == 0),
        _checks.Values.Count(code => code is not null and not 0), _checks.Values.Count(code => code is null),
        _skipped, _repeats, _lastExit)
    {
        RepeatLimit = repeatLimit,
        AnswerOnly = AnswerOnly,
        NewResults = _newResults,
        RepeatedResults = _repeatedResults,
        PendingPreview = _preview
    };

    internal void ResetRepetition()
    {
        _seen.Clear();
        _repeats = _newResults = _repeatedResults = 0;
    }

    internal void Observe(AgentStep step, ModelContinuation? continuation)
    {
        if (step.Exchanges.IsEmpty)
            return;
        _newResults = _repeatedResults = 0;
        var comparable = true;
        var rejected = step.RejectedBatch();
        foreach (var (call, result) in step.Exchanges)
        {
            if (result.Status == ToolStatus.Skipped)
                _skipped++;
            if (call.Name is "apply_patch" or "commit_patch" &&
                result.Status is not (ToolStatus.Skipped or ToolStatus.InvalidArguments))
            {
                _preview = false;
            }
            switch (result.Observation)
            {
                case ToolObservation.Invalid error:
                    Count(error);
                    break;
                case null when rejected && result.Status == ToolStatus.Skipped:
                    break;
                case ToolObservation.Read or ToolObservation.Image or ToolObservation.Search or ToolObservation.Plan:
                    Count(result.Observation);
                    break;
                case ToolObservation.Page page:
                    Count(page, continuation?.Covers(page) == true);
                    break;
                case ToolObservation.Command command:
                    // Failed builds often print a different elapsed time on each invocation.
                    var key = command is { Verify: true, ExitCode: not null and not 0 }
                        ? command with { ResultHash = 0 } : command;
                    Count(key);
                    _lastExit = command.ExitCode;
                    if (command.Verify)
                        _checks[(command.Directory, command.Text)] = command.ExitCode;
                    break;
                case ToolObservation.Patch { Preview: true }:
                    _previews++;
                    _preview = true;
                    _newResults++;
                    break;
                case ToolObservation.Patch:
                    _commits++;
                    _lastExit = null;
                    _seen.Clear();
                    _newResults++;
                    foreach (var check in _checks.Keys)
                        _checks[check] = null;
                    break;
                default:
                    comparable = false;
                    break;
            }
        }
        _repeats = comparable && _newResults == 0 && _repeatedResults > 0 ? _repeats + 1 : 0;
    }

    private void Count(ToolObservation observation, bool alreadyVisible = false)
    {
        if (!_seen.Add(observation) || alreadyVisible)
            _repeatedResults++;
        else
            _newResults++;
    }
}
