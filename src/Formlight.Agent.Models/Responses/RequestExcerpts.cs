using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models.Responses;

// Only instantiated for explicit recordings. Never serialize a full request or an SDK continuation.
internal sealed partial class RequestExcerpts(string key)
{
    private readonly string _encoded = JsonEncodedText.Encode(key).ToString();
    private readonly List<InputExcerpt> _items = [];
    private int _remaining = 16 * 1024;

    internal void Add(int index, InputSource source, JsonElement value)
    {
        // Reserve separate space for fixed definitions and the budget, even after large tool batches.
        var fixedPart = source is InputSource.Instructions or InputSource.Tools or InputSource.Budget;
        var cap = fixedPart ? 4096 : Math.Min(_remaining, 2048);
        if (cap == 0)
            return;
        var text = source switch
        {
            InputSource.Instructions => value.GetString(),
            InputSource.Tools => value.GetRawText(),
            InputSource.Evidence when value.TryGetProperty("output", out var result) => ExtractOutputText(result),
            InputSource.History or InputSource.Prompt or InputSource.Correction or InputSource.Evidence or InputSource.Budget
                when value.TryGetProperty("content", out var content) => ExtractOutputText(content),
            _ => null
        };
        if (text is null)
            return;
        var display = Redact(text, cap, source == InputSource.Instructions);
        _items.Add(new(index, display));
        if (!fixedPart)
            _remaining = Math.Max(0, _remaining - display.Length);
    }

    // Suppress the whole field on a match, including secrets that straddle the preview boundary.
    private string Redact(string text, int cap, bool builtIn)
    {
        if (text.Contains(key, StringComparison.Ordinal) || text.Contains(_encoded, StringComparison.Ordinal) ||
            !builtIn && Sensitive().IsMatch(text))
        {
            return "[redacted]";
        }
        var safe = Identifier().Replace(text[..Math.Min(text.Length, cap + 36)], "[id]");
        if (text.Length <= cap)
            return safe;
        var cut = Utf16Text.PrefixEnd(safe, Math.Min(safe.Length, cap));
        return safe[..cut] + "\n[excerpt truncated]";
    }

    internal ImmutableArray<InputExcerpt> Finish()
    {
        return [.. _items];
    }

    private static string? ExtractOutputText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString();
        if (value.ValueKind != JsonValueKind.Array)
            return null;

        List<string> parts = [];
        var omittedImage = false;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            if (item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.ValueEquals("input_image"))
            {
                omittedImage = true;
                continue;
            }
            if (item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                parts.Add(text.GetString()!);
        }

        if (omittedImage)
            parts.Add("[image omitted]");
        return parts.Count == 0 ? null : string.Join('\n', parts);
    }

    [GeneratedRegex(@"(?i)authorization|bearer\s|session[ _-]?(id|key|handle)|api[ _-]?key|password|secret|credential|cookie|access[ _-]?(token|code)|private[ _-]?key|encrypted_content|sk-[\w-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex Sensitive();

    [GeneratedRegex(@"(?i)\b[0-9a-f]{8}(?:-?[0-9a-f]{4}){3}-?[0-9a-f]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
