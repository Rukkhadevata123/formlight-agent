using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Formlight.Agent.Core.Loop;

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
