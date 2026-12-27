using System.Collections.Immutable;

namespace Formlight.Agent.Core.Loop;

internal sealed class TurnRecorder
{
    private readonly List<RecordedRequest> _requests = [];
    private readonly List<RecordedEvent> _events = [];
    private readonly Dictionary<string, int> _slots = [];
    private ImmutableArray<InputExcerpt> _excerpts = [];
    private bool _truncated;

    internal static string Name(string name)
    {
        return name is "read_file" or "read_image" or "find_files" or "search_text" or "read_output" or "read_skill" or "bash"
            or "apply_patch" or "commit_patch" or "start_job" or "job_status" or "web_search" or "web_fetch" ? name : "unknown";
    }

    internal void Start(int number)
    {
        if (number > 1)
            Save();
        _events.Clear();
        _slots.Clear();
        _excerpts = [];
        _truncated = false;
    }

    internal void Observe(ModelEvent update)
    {
        if (update is RequestPrepared input)
        {
            _excerpts = input.Excerpts;
            return;
        }
        if (_events.Count >= 2048)
        {
            _truncated = true;
            return;
        }
        RecordedEvent? next = update switch
        {
            TextDelta delta => new(StreamAction.Text, 0, delta.Text.Length),
            CallStarted call => new(StreamAction.Open, Slot(call.Id), Tool: Name(call.Name)),
            ArgumentsDelta args => new(StreamAction.Arguments, Slot(args.Id), args.Fragment.Length),
            CallCompleted call => new(StreamAction.Close, Slot(call.Id)),
            ResponseCompleted => new(StreamAction.Complete, 0),
            ResponseIncomplete or ResponseFailed => new(StreamAction.Incomplete, 0),
            _ => null
        };
        if (next is null)
            return;
        if (next.Action is StreamAction.Text or StreamAction.Arguments && _events.Count > 0 &&
            _events[^1].Action == next.Action && _events[^1].Slot == next.Slot)
        {
            _events[^1] = next with { Characters = _events[^1].Characters + next.Characters };
        }
        else
        {
            _events.Add(next);
        }
    }

    private int Slot(string id)
    {
        _slots.TryAdd(id, _slots.Count + 1);
        return _slots[id];
    }

    internal void ObserveResults(AgentStep step)
    {
        foreach (var (call, result) in step.Exchanges)
            _events.Add(new(StreamAction.Result, Slot(call.Id), Status: result.Status));
    }

    private void Save()
    {
        _requests.Add(new(_excerpts, [.. _events], _truncated));
    }

    internal TurnRecording Finish()
    {
        Save();
        return new([.. _requests]);
    }
}
