using System.Text.Json;
using Formlight.Agent.Core;
using Microsoft.ML.Tokenizers;

namespace Formlight.Agent.Models;

// Estimate the final input, including tool schemas and private continuation items. Wire JSON escaping
// and request options such as max_output_tokens aren't part of the text the provider tokenizes.
internal static class InputTokenEstimate
{
    private static readonly Lazy<Tokenizer> Encoding = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    internal static RequestPrepared? MeasureWithinLimit(BinaryData request, int limit, CancellationToken token)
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
                remaining--;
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
        if (remaining < 0)
            return null;
        var effort = root.TryGetProperty("reasoning", out var options) && options.TryGetProperty("effort", out var value)
            ? value.GetString() : null;
        return new(instructions, tools, outputs, limit - remaining - instructions - tools - outputs,
            limit, root.GetProperty("max_output_tokens").GetInt32(), effort);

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
            while (!text.IsEmpty && remaining >= 0)
            {
                token.ThrowIfCancellationRequested();
                var length = Math.Min(text.Length, 4096);
                if (length < text.Length && char.IsHighSurrogate(text[length - 1]))
                    length--;
                remaining -= Encoding.Value.CountTokens(text[..length]);
                text = text[length..];
            }
        }
    }
}
