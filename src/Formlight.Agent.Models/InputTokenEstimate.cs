using System.Text.Json;
using Formlight.Agent.Core;
using Microsoft.ML.Tokenizers;

namespace Formlight.Agent.Models;

// Estimate the final input, including tool schemas and private continuation items. Wire JSON escaping
// and request options such as max_output_tokens aren't part of the text the provider tokenizes.
internal static class InputTokenEstimate
{
    private static readonly Lazy<Tokenizer> Encoding = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    internal static int CountText(ReadOnlySpan<char> text, int limit, CancellationToken token)
    {
        var count = 0;
        while (!text.IsEmpty && count <= limit)
        {
            token.ThrowIfCancellationRequested();
            var length = Math.Min(text.Length, 4096);
            if (length < text.Length && char.IsHighSurrogate(text[length - 1]))
                length--;
            count += Encoding.Value.CountTokens(text[..length]);
            text = text[length..];
        }
        return count;
    }

    // The last developer message is the only changed string. Count its delta, including the final hint.
    internal static (string Tail, RequestPrepared Input) WithHeadroom(string guidance, RequestPrepared input)
    {
        var available = input.InputLimit - input.EstimatedTokens;
        // Leave space for the hint itself. When the window is full, keep the original request intact.
        var spare = Math.Max(0, available - 64);
        var hint = $"\nEstimated spare input: ~{spare} of {input.InputLimit} tokens.";
        if (spare < input.InputLimit / 10)
            hint += " Limit tool output. Prioritize verification and finish soon.";
        var updated = guidance + hint;
        var delta = Encoding.Value.CountTokens(updated) - Encoding.Value.CountTokens(guidance);
        if (delta > available)
            return (guidance, input);
        var part = input.Parts.Single(p => p.Source == InputSource.Budget);
        var index = input.Parts.IndexOf(part);
        var excerpts = input.Excerpts;
        if (excerpts.FirstOrDefault(e => e.Index == index) is { } old && old.Text == guidance)
            excerpts = excerpts.Replace(old, new(index, updated));
        return (updated, input with
        {
            Messages = input.Messages + delta,
            Parts = input.Parts.SetItem(index, part with { Tokens = part.Tokens + delta }),
            Excerpts = excerpts
        });
    }

    internal static RequestPrepared? MeasureWithinLimit(BinaryData request, int limit, InputPart[] sources,
        string? recordingKey, CancellationToken token)
    {
        using var document = JsonDocument.Parse(request.ToMemory());
        var remaining = limit;
        var root = document.RootElement;
        var instructions = 0;
        var tools = 0;
        var outputs = 0;
        List<InputPart> parts = [];
        var capture = recordingKey is null ? null : new RequestExcerpts(recordingKey);
        foreach (var field in root.EnumerateObject())
        {
            var before = remaining;
            if (field.Name == "input")
            {
                if (field.Value.GetArrayLength() != sources.Length)
                    throw new InvalidDataException("Request item count differs from the input layout.");
                var index = 0;
                foreach (var item in field.Value.EnumerateArray())
                {
                    var start = remaining;
                    if (index == 0)
                        remaining--; // input array envelope
                    Count(item);
                    if (remaining < 0)
                        return null;
                    var source = sources[index++];
                    if (source.Source == InputSource.Evidence)
                        outputs += start - remaining;
                    Add(source with { Tokens = start - remaining }, item);
                }
            }
            else if (field.Name is "instructions" or "tools")
            {
                Count(field.Value);
                if (field.Name == "tools")
                    tools = before - remaining;
                else
                    instructions = before - remaining;
                if (remaining < 0)
                    return null;
                Add(new(field.Name == "tools" ? InputSource.Tools : InputSource.Instructions, before - remaining), field.Value);
            }
        }
        var effort = root.TryGetProperty("reasoning", out var options) && options.TryGetProperty("effort", out var value)
            ? value.GetString() : null;
        return new(instructions, tools, outputs, limit - remaining - instructions - tools - outputs,
            limit, root.GetProperty("max_output_tokens").GetInt32(), effort)
        {
            Parts = [.. parts],
            Excerpts = capture?.Finish() ?? []
        };

        void Add(InputPart part, JsonElement value)
        {
            parts.Add(part);
            capture?.Add(parts.Count - 1, part.Source, value);
        }

        void Count(JsonElement value)
        {
            if (remaining < 0)
                return;
            // Account for item boundaries and field names. The actual framing is provider-specific.
            remaining--;
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        remaining -= CountText(property.Name, remaining, token);
                        Count(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        Count(item);
                    break;
                case JsonValueKind.String:
                    remaining -= CountText(value.GetString()!, remaining, token);
                    break;
            }
        }
    }
}
