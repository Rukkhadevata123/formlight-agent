using System.Text.Json;

namespace Formlight.Agent.Models;

/// <summary>Remove the current provider credential before recording tool output.</summary>
public sealed class OutputRedactor(string key)
{
    private readonly string _encoded = JsonEncodedText.Encode(key).ToString();

    /// <summary>Filter a serialized tool envelope.</summary>
    public string Json(string json)
    {
        return json.Replace(_encoded, "[redacted]", StringComparison.Ordinal);
    }

    /// <summary>Retain any unfinished credential or surrogate in the caller's per-pipe buffer.</summary>
    public string Chunk(ReadOnlySpan<char> text, ref string pending, bool final = false)
    {
        var value = string.Concat(pending, text).Replace(key, "[redacted]", StringComparison.Ordinal);
        pending = "";
        if (!final && value.Length > 0)
        {
            var start = Math.Max(0, value.Length - key.Length + 1);
            while (start < value.Length && !key.AsSpan().StartsWith(value.AsSpan(start), StringComparison.Ordinal))
                start++;
            if (start > 0 && char.IsHighSurrogate(value[start - 1]))
                start--;
            pending = value[start..];
            value = value[..start];
        }
        return value;
    }
}
