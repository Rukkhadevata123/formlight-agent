using System.Text.Json;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models;

/// <summary>Remove the current provider credential before recording tool output.</summary>
public sealed class OutputRedactor
{
    private readonly string[] _keys;
    private readonly string[] _encoded;

    /// <summary>Filter one configured credential.</summary>
    public OutputRedactor(string key) : this([key]) { }

    private OutputRedactor(string[] keys)
    {
        _keys = [.. keys.Distinct(StringComparer.Ordinal).OrderByDescending(k => k.Length)];
        _encoded = [.. _keys.Select(k => JsonEncodedText.Encode(k).ToString())];
    }

    internal OutputRedactor Combine(OutputRedactor other)
    {
        return new([.. _keys, .. other._keys]);
    }

    /// <summary>Filter plain text before indexing instructions or reading a skill.</summary>
    public string Text(string text)
    {
        foreach (var key in _keys)
            text = text.Replace(key, "[redacted]", StringComparison.Ordinal);
        return text;
    }

    /// <summary>Filter a serialized tool envelope.</summary>
    public string Json(string json)
    {
        foreach (var key in _encoded)
            json = json.Replace(key, "[redacted]", StringComparison.Ordinal);
        return json;
    }

    /// <summary>Retain any unfinished credential or surrogate in the caller's per-pipe buffer.</summary>
    public string Chunk(ReadOnlySpan<char> text, ref string pending, bool final = false)
    {
        var value = Text(string.Concat(pending, text));
        pending = "";
        if (!final && value.Length > 0)
        {
            var start = Math.Max(0, value.Length - _keys[0].Length + 1);
            while (start < value.Length && !_keys.Any(key => key.AsSpan().StartsWith(value.AsSpan(start), StringComparison.Ordinal)))
                start++;
            start = Utf16Text.PrefixEnd(value, start);
            pending = value[start..];
            value = value[..start];
        }
        return value;
    }
}
