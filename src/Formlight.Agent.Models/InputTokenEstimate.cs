using System.Text.Json;
using Formlight.Agent.Core;
using Microsoft.ML.Tokenizers;

namespace Formlight.Agent.Models;

// Estimate the final input, including tool schemas and private continuation items. Wire JSON escaping
// and request options such as max_output_tokens aren't part of the text the provider tokenizes.
internal static class InputTokenEstimate
{
    private static readonly Lazy<Tokenizer> Encoding = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    internal static RequestPrepared Check(BinaryData request, int limit, CancellationToken token)
    {
        using var document = JsonDocument.Parse(request.ToMemory());
        var remaining = limit;
        var root = document.RootElement;
        var instructions = 0;
        var tools = 0;
        var outputs = 0;
        foreach (var field in root.EnumerateObject())
        {
            var before = remaining;
            if (field.Name == "input")
            {
                Consume(1);
                foreach (var item in field.Value.EnumerateArray())
                {
                    var start = remaining;
                    Count(item);
                    if (item.TryGetProperty("type", out var kind) && kind.ValueEquals("function_call_output"))
                        outputs += start - remaining;
                }
            }
            else if (field.Name is "instructions" or "tools")
            {
                Count(field.Value);
                if (field.Name == "tools")
                    tools = before - remaining;
                else
                    instructions = before - remaining;
            }
        }
        var effort = root.TryGetProperty("reasoning", out var options) && options.TryGetProperty("effort", out var value)
            ? value.GetString() : null;
        return new(instructions, tools, outputs, limit - remaining - instructions - tools - outputs,
            limit, root.GetProperty("max_output_tokens").GetInt32(), effort);

        void Count(JsonElement value)
        {
            // Account for item boundaries and field names. The actual framing is provider-specific.
            Consume(1);
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        CountText(property.Name);
                        Count(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        Count(item);
                    break;
                case JsonValueKind.String:
                    CountText(value.GetString()!);
                    break;
            }
        }

        void CountText(ReadOnlySpan<char> text)
        {
            // Bound work on a single very long identifier and allow cancellation between chunks.
            while (!text.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var length = Math.Min(text.Length, 4096);
                if (length < text.Length && char.IsHighSurrogate(text[length - 1]))
                    length--;
                Consume(Encoding.Value.CountTokens(text[..length]));
                text = text[length..];
            }
        }

        void Consume(int count)
        {
            remaining -= count;
            if (remaining < 0)
                throw new InvalidDataException($"Estimated input exceeds {limit} tokens. Shorten the request or tool output.");
        }
    }
}
