using System.Text;
using Formlight.Agent.Core;
using OpenAI.Responses;

namespace Formlight.Agent.Models;

#pragma warning disable OPENAI001 // The SDK marks Responses streaming events as experimental.

// Output indices route interleaved fragments. Only call_id pairs a tool result with the next request.
internal sealed class ResponsesStream
{
    private sealed class Pending(FunctionCallResponseItem item)
    {
        internal FunctionCallResponseItem Item => item;
        internal StringBuilder Arguments { get; } = new();
    }

    private readonly Dictionary<int, Pending> _pending = [];
    private readonly Dictionary<int, FunctionCallResponseItem> _finished = [];
    private readonly StringBuilder _text = new();
    private bool _completed;
    internal bool HasText => _text.Length != 0;

    internal IEnumerable<ModelEvent> Append(StreamingResponseUpdate update)
    {
        if (_completed)
            throw new InvalidDataException("Unexpected event after response completion.");
        switch (update)
        {
            case StreamingResponseOutputTextDeltaUpdate text:
                if (text.Delta is null)
                    throw new InvalidDataException("Missing text fragment.");
                _text.Append(text.Delta);
                yield return new TextDelta(text.Delta);
                break;
            case StreamingResponseOutputItemAddedUpdate { Item: FunctionCallResponseItem start } added:
                if (_finished.ContainsKey(added.OutputIndex) || !_pending.TryAdd(added.OutputIndex, new Pending(start)))
                    throw new InvalidDataException("Duplicate function item.");
                yield return new CallStarted(start.CallId, start.FunctionName);
                break;
            case StreamingResponseFunctionCallArgumentsDeltaUpdate delta:
                var call = Find(delta.OutputIndex, delta.ItemId);
                var fragment = delta.Delta?.ToString() ?? throw new InvalidDataException("Missing argument fragment.");
                call.Arguments.Append(fragment);
                yield return new ArgumentsDelta(call.Item.CallId, fragment);
                break;
            case StreamingResponseOutputItemDoneUpdate { Item: FunctionCallResponseItem end } done:
                var pending = Find(done.OutputIndex, end.Id);
                var args = end.FunctionArguments?.ToString() ?? throw new InvalidDataException("Missing tool arguments.");
                if (pending.Item.CallId != end.CallId || pending.Item.FunctionName != end.FunctionName ||
                    pending.Arguments.Length > 0 && !pending.Arguments.Equals(args.AsSpan()))
                {
                    throw new InvalidDataException("Function item changed while streaming.");
                }
                if (pending.Arguments.Length == 0)
                    yield return new ArgumentsDelta(end.CallId, args);
                _pending.Remove(done.OutputIndex);
                _finished.Add(done.OutputIndex, end);
                yield return new CallCompleted(end.CallId);
                break;
            case StreamingResponseIncompleteUpdate:
                throw new InvalidDataException("Model response was incomplete.");
            case StreamingResponseErrorUpdate or StreamingResponseFailedUpdate:
                throw new InvalidDataException("Model response failed.");
        }
    }

    private Pending Find(int index, string itemId)
    {
        return _pending.TryGetValue(index, out var call) && call.Item.Id == itemId
            ? call
            : throw new InvalidDataException("Unknown function item.");
    }

    internal void Verify(ResponseResult response)
    {
        if (_completed || response?.Status != ResponseStatus.Completed || _pending.Count != 0)
            throw new InvalidDataException("Response ended without a consistent completion.");
        var count = 0;
        for (var index = 0; index < response.OutputItems.Count; index++)
        {
            var item = response.OutputItems[index];
            if (item is MessageResponseItem or ReasoningResponseItem)
                continue;
            if (item is not FunctionCallResponseItem call || !_finished.TryGetValue(index, out var end) ||
                call.Id != end.Id || call.CallId != end.CallId || call.FunctionName != end.FunctionName ||
                call.FunctionArguments?.ToString() != end.FunctionArguments.ToString())
            {
                throw new InvalidDataException("Unverified tool call in final response.");
            }
            count++;
        }
        var text = response.GetOutputText();
        if (count != _finished.Count || count == 0 && string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("Missing final output or function item.");
        if (HasText && !_text.Equals(text.AsSpan()))
            throw new InvalidDataException("Final text differs from streamed output.");
        if (text.AsSpan().TrimStart().StartsWith("<｜｜DSML｜｜", StringComparison.Ordinal))
            throw new InvalidDataException("The provider returned tool markup as plain text.");
        _completed = true;
    }
}
#pragma warning restore OPENAI001
