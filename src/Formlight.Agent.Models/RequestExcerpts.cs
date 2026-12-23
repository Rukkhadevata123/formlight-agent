using System.Collections.Immutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models;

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
            InputSource.Evidence when value.TryGetProperty("output", out var result) => result.GetString(),
            InputSource.History or InputSource.Prompt or InputSource.Correction or InputSource.Evidence or InputSource.Budget
                => value.GetProperty("content")[0].GetProperty("text").GetString(),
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
        var cut = Math.Min(safe.Length, cap);
        if (cut > 0 && char.IsHighSurrogate(safe[cut - 1]))
            cut--;
        return safe[..cut] + "\n[excerpt truncated]";
    }

    internal ImmutableArray<InputExcerpt> Finish()
    {
        return [.. _items];
    }

    [GeneratedRegex(@"(?i)authorization|bearer\s|session[ _-]?(id|key|handle)|api[ _-]?key|password|secret|credential|cookie|access[ _-]?(token|code)|private[ _-]?key|encrypted_content|sk-[\w-]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex Sensitive();

    [GeneratedRegex(@"(?i)\b[0-9a-f]{8}(?:-?[0-9a-f]{4}){3}-?[0-9a-f]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
