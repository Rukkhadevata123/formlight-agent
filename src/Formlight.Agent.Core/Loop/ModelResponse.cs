using System.Text;

namespace Formlight.Agent.Core.Loop;

// One buffer per model request. Fragments can interleave, but dispatch follows start order.
internal sealed class ModelResponse
{
    private const int MaxCalls = 32;
    // A memory guard for malformed streams, independent of the provider's generation budget.
    private const int MaxResponseCharacters = 4 * 1024 * 1024;
    private readonly Dictionary<string, PendingCall> _byId = [];
    private readonly List<PendingCall> _ordered = [];
    private readonly StringBuilder _text = new();
    private int _remaining = MaxResponseCharacters;

    internal ResponseCompleted? Completion { get; private set; }
    internal string Text => _text.ToString();
    internal bool HasCalls => _ordered.Count != 0;
    internal ContextCheckpoint? Compaction { get; set; }

    private sealed class PendingCall(string id, string name)
    {
        internal string Id => id;
        internal string Name => name;
        internal StringBuilder Arguments { get; } = new();
        internal bool Closed { get; set; }
    }

    internal void Append(ModelEvent update)
    {
        if (Completion is not null)
            throw new InvalidDataException("Received more events after response completion.");

        switch (update)
        {
            case TextDelta text:
                Reserve(text.Text.Length);
                _text.Append(text.Text);
                break;

            case CallStarted start:
                if (_ordered.Count == MaxCalls)
                    throw new InvalidDataException("Too many tool calls.");
                if (string.IsNullOrWhiteSpace(start.Id) || string.IsNullOrWhiteSpace(start.Name))
                    throw new InvalidDataException("A tool call requires an ID and name.");
                Reserve(start.Id.Length);
                Reserve(start.Name.Length);
                var call = new PendingCall(start.Id, start.Name);
                if (!_byId.TryAdd(start.Id, call))
                    throw new InvalidDataException($"Duplicate tool call ID '{start.Id}'.");
                _ordered.Add(call);
                break;

            case ArgumentsDelta args:
                Reserve(args.Fragment.Length);
                GetOpenCall(args.Id).Arguments.Append(args.Fragment);
                break;

            case CallCompleted end:
                GetOpenCall(end.Id).Closed = true;
                break;

            case ResponseCompleted completed:
                foreach (var item in _ordered)
                {
                    if (!item.Closed)
                        throw new InvalidDataException($"Tool call '{item.Id}' is incomplete.");
                }
                Completion = completed;
                break;

            default:
                throw new InvalidDataException("Unknown model event.");
        }
    }

    internal IEnumerable<ToolCall> Calls()
    {
        foreach (var call in _ordered)
            yield return new ToolCall(call.Id, call.Name, call.Arguments.ToString());
    }

    private PendingCall GetOpenCall(string id)
    {
        return _byId.TryGetValue(id, out var call) && !call.Closed
            ? call
            : throw new InvalidDataException($"No open tool call for '{id}'.");
    }

    private void Reserve(int length)
    {
        if (length > _remaining)
            throw new InvalidDataException("Model response exceeds the character limit.");
        _remaining -= length;
    }
}
