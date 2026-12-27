using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models.Responses;
using Microsoft.ML.Tokenizers;

namespace Formlight.Agent.Models;

/// <summary>Local estimates used for both source budgets and the final request.</summary>
public static class InputTokenEstimate
{
    private static readonly Lazy<Tokenizer> Encoding = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    /// <summary>Stop once the requested limit is exceeded.</summary>
    public static int CountText(ReadOnlySpan<char> text, int limit, CancellationToken token)
    {
        var count = 0;
        while (!text.IsEmpty && count <= limit)
        {
            token.ThrowIfCancellationRequested();
            var length = text.Length <= 4096 ? text.Length : Utf16Text.PrefixEnd(text, 4096);
            count += Encoding.Value.CountTokens(text[..length]);
            text = text[length..];
        }
        return count;
    }

    /// <summary>Fit a prefix to an estimated content budget without splitting a surrogate pair.</summary>
    public static string Prefix(string text, int budget, CancellationToken token)
    {
        if (CountText(text, budget, token) <= budget)
            return text;
        var low = 0;
        var high = text.Length;
        while (high > low + 1)
        {
            var middle = (low + high) / 2;
            var end = Utf16Text.PrefixEnd(text, middle);
            if (CountText(text.AsSpan(0, end), budget, token) <= budget)
                low = middle;
            else
                high = middle;
        }
        return text[..Utf16Text.PrefixEnd(text, low)];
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

    // Include schemas and private items. Exclude wire escaping and options such as max_output_tokens.
    internal static RequestPrepared? MeasureWithinLimit(BinaryData request, int limit, InputPart[] sources,
        string? recordingKey, CancellationToken token, bool privateInstructions, ReadOnlySpan<InputPart> prefix)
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
                foreach (var previous in prefix)
                {
                    remaining -= previous.Tokens;
                    if (remaining < 0)
                        return null;
                    if (previous.Source == InputSource.Evidence)
                        outputs += previous.Tokens;
                    parts.Add(previous);
                }
                var index = 0;
                foreach (var item in field.Value.EnumerateArray())
                {
                    var start = remaining;
                    if (index == 0 && prefix.IsEmpty)
                        remaining--; // input array envelope
                    var source = sources[index++];
                    if (source.Source == InputSource.Image)
                        remaining -= source.Tokens; // Visual estimate includes the envelope. Never tokenize the data URL.
                    else
                        Count(item, source.Tokens);
                    if (remaining < 0)
                        return null;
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
            if (part.Origin is null && !(privateInstructions && part.Source == InputSource.Instructions))
                capture?.Add(parts.Count - 1, part.Source, value);
        }

        void Count(JsonElement value, int imageTokens = 0)
        {
            if (remaining < 0)
                return;
            if (value.ValueKind == JsonValueKind.Object &&
                value.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String &&
                type.ValueEquals("input_image"))
            {
                // Charge the pixel-based visual estimate without tokenizing the embedded base64 data URL.
                remaining -= imageTokens;
                return;
            }
            // Account for item boundaries and field names. The actual framing is provider-specific.
            remaining--;
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in value.EnumerateObject())
                    {
                        remaining -= CountText(property.Name, remaining, token);
                        Count(property.Value, imageTokens);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                        Count(item, imageTokens);
                    break;
                case JsonValueKind.String:
                    remaining -= CountText(value.GetString()!, remaining, token);
                    break;
            }
        }
    }
}
