namespace Formlight.Agent.Web.Components.Transcript;

internal readonly record struct DiffLine(string? Kind, string Gutter, string Text);

internal static class DiffParser
{
    internal static DiffLine[] Parse(string text)
    {
        var raw = text.TrimEnd('\n').Split('\n');
        var result = new DiffLine[raw.Length];
        int? oldLine = null, newLine = null;
        int oldRemaining = 0, newRemaining = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            var line = raw[i];
            if (line.StartsWith("@@ ", StringComparison.Ordinal) &&
                TryParseHunk(line, out var oldStart, out var oldCount, out var newStart, out var newCount))
            {
                oldLine = oldStart;
                newLine = newStart;
                oldRemaining = oldCount;
                newRemaining = newCount;
                result[i] = new("hunk", " ··  ··", line);
                continue;
            }
            var inHunk = oldRemaining > 0 || newRemaining > 0;
            if (IsHeader(line, inHunk))
            {
                oldLine = null;
                newLine = null;
                oldRemaining = 0;
                newRemaining = 0;
                result[i] = new("meta", "", line);
                continue;
            }
            if (inHunk && line.StartsWith('\\'))
            {
                result[i] = new("meta", "", line);
                continue;
            }
            if (inHunk && line.StartsWith('+') && newLine is { } added && newRemaining > 0)
            {
                result[i] = new("added", $"    {added,3}", line);
                newLine = added + 1;
                newRemaining--;
            }
            else if (inHunk && line.StartsWith('-') && oldLine is { } removed && oldRemaining > 0)
            {
                result[i] = new("removed", $"{removed,3}    ", line);
                oldLine = removed + 1;
                oldRemaining--;
            }
            else if (inHunk && line.StartsWith(' ') && oldLine is { } o && newLine is { } n && oldRemaining > 0 && newRemaining > 0)
            {
                result[i] = new(null, $"{o,3} {n,3}", line);
                oldLine = o + 1;
                newLine = n + 1;
                oldRemaining--;
                newRemaining--;
            }
            else
            {
                var kind = line switch
                {
                    ['+', ..] => "added",
                    ['-', ..] => "removed",
                    ['@', '@', ..] => "hunk",
                    _ => null
                };
                result[i] = new(kind, "", line);
            }
        }
        return result;
    }

    private static bool IsHeader(string line, bool inHunk)
    {
        return line.StartsWith("diff --git ", StringComparison.Ordinal) || line.StartsWith("# ", StringComparison.Ordinal) ||
            (!inHunk && (line.StartsWith("+++ ", StringComparison.Ordinal) || line.StartsWith("--- ", StringComparison.Ordinal) ||
                line is "+++" or "---" || line.StartsWith("index ", StringComparison.Ordinal)));
    }

    private static bool TryParseHunk(string line, out int oldStart, out int oldCount, out int newStart, out int newCount)
    {
        oldStart = 0;
        oldCount = 0;
        newStart = 0;
        newCount = 0;
        var minus = line.IndexOf('-', 3);
        var plus = line.IndexOf('+', minus > 0 ? minus + 1 : 3);
        return minus >= 0 && plus >= 0 &&
            TryReadRange(line.AsSpan(minus + 1), out oldStart, out oldCount) &&
            TryReadRange(line.AsSpan(plus + 1), out newStart, out newCount);
    }

    private static bool TryReadRange(ReadOnlySpan<char> span, out int start, out int count)
    {
        count = 1;
        return TryReadNumber(span, out start, out var consumed) &&
            (consumed >= span.Length || span[consumed] != ',' || TryReadNumber(span[(consumed + 1)..], out count, out _));
    }

    private static bool TryReadNumber(ReadOnlySpan<char> span, out int value, out int consumed)
    {
        value = 0;
        consumed = 0;
        while (consumed < span.Length && char.IsAsciiDigit(span[consumed]))
            consumed++;
        return consumed > 0 && int.TryParse(span[..consumed], out value);
    }
}
