using System.Text.Json;
using Microsoft.ML.Tokenizers;

namespace Formlight.Agent.Models;

// Estimate the final input, including tool schemas and private continuation items. Wire JSON escaping
// and request options such as max_output_tokens aren't part of the text the provider tokenizes.
internal static class InputTokenEstimate
{
    private static readonly Lazy<Tokenizer> Encoding = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    internal static void Check(BinaryData request, int limit, CancellationToken token)
    {
        using var document = JsonDocument.Parse(request.ToMemory());
        var remaining = limit;
        foreach (var field in document.RootElement.EnumerateObject())
        {
            if (field.Name is "instructions" or "tools" or "input")
                Count(field.Value);
        }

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
