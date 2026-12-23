using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Replayable stream structure. Raw text, arguments, call IDs and provider state are deliberately absent.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StreamAction>))]
public enum StreamAction
{
    /// <summary>Assistant text.</summary>
    Text,
    /// <summary>Function call opened.</summary>
    Open,
    /// <summary>Argument fragment.</summary>
    Arguments,
    /// <summary>Function call closed.</summary>
    Close,
    /// <summary>Response confirmed.</summary>
    Complete,
    /// <summary>Provider stopped generation.</summary>
    Incomplete,
    /// <summary>Receipt paired with the original model call before its identifier is discarded.</summary>
    Result
}

/// <summary>Slots are local to one request. Adjacent fragments of the same kind and slot are coalesced.</summary>
public sealed record RecordedEvent(StreamAction Action, int Slot, int Characters = 0, string? Tool = null,
    ToolStatus? Status = null);

/// <summary>One bounded capture, including attempts that ended before the first token.</summary>
public sealed record RecordedRequest(ImmutableArray<InputExcerpt> Excerpts, ImmutableArray<RecordedEvent> Events,
    bool Truncated)
{
    /// <summary>Rebuild the call sequence with inert placeholders using the live response state machine.</summary>
    public string Replay(AgentStep? accepted)
    {
        if (Truncated)
            return "Truncated";
        var response = new ModelResponse();
        var receipts = 0;
        try
        {
            foreach (var item in Events)
            {
                var slot = item.Slot.ToString();
                if (item.Action == StreamAction.Result)
                {
                    if (response.Completion is null || accepted is null || receipts >= accepted.Exchanges.Length ||
                        item.Slot != receipts + 1 || item.Status != accepted.Exchanges[receipts].Result.Status)
                    {
                        return "Mismatch";
                    }
                    receipts++;
                    continue;
                }
                if (item.Action == StreamAction.Incomplete)
                    return "Incomplete";
                response.Append(item.Action switch
                {
                    StreamAction.Open => new CallStarted(slot, item.Tool ?? "unknown"),
                    StreamAction.Arguments => new ArgumentsDelta(slot, " "),
                    StreamAction.Close => new CallCompleted(slot),
                    StreamAction.Text => new TextDelta("…"),
                    StreamAction.Complete => new ResponseCompleted(),
                    _ => throw new InvalidDataException()
                });
            }
        }
        catch (InvalidDataException) { return "InvalidStream"; }
        if (response.Completion is null)
            return Events.Length == 0 ? "NoResponse" : "Interrupted";
        if (accepted is null)
            return "NotAccepted";
        var pairs = response.Calls().Select(c => (c.Id, c.Name));
        return receipts == accepted.Exchanges.Length &&
            pairs.SequenceEqual(accepted.Exchanges.Select((e, i) => ((i + 1).ToString(), TurnRecorder.Name(e.Call.Name))))
            ? "Matched" : "Mismatch";
    }
}

/// <summary>Optional local capture, with one entry per attempted model request.</summary>
public sealed record TurnRecording(ImmutableArray<RecordedRequest> Requests);

internal sealed class TurnRecorder
{
    private readonly List<RecordedRequest> _requests = [];
    private readonly List<RecordedEvent> _events = [];
    private readonly Dictionary<string, int> _slots = [];
    private ImmutableArray<InputExcerpt> _excerpts = [];
    private bool _truncated;

    internal static string Name(string name)
    {
        return name is "read_file" or "read_output" or "read_skill" or "bash" or "apply_patch" or "commit_patch" or "start_job" or "job_status" ? name : "unknown";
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
            ResponseIncomplete => new(StreamAction.Incomplete, 0),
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
