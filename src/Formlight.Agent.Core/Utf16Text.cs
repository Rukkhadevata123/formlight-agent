namespace Formlight.Agent.Core;

/// <summary>UTF-16 offsets in text selections and bounded previews. Callers choose the budget and omission policy.</summary>
public static class Utf16Text
{
    /// <summary>Move an exclusive end left if the last character is a high surrogate.</summary>
    public static int PrefixEnd(ReadOnlySpan<char> text, int end)
    {
        return end > 0 && char.IsHighSurrogate(text[end - 1]) ? end - 1 : end;
    }

    /// <summary>True if an in-range offset does not point to the low half of a pair.</summary>
    public static bool IsBoundary(ReadOnlySpan<char> text, int index)
    {
        return index == text.Length || !char.IsLowSurrogate(text[index]);
    }

    /// <summary>Move a suffix start right to exclude a split character.</summary>
    public static int SuffixStart(ReadOnlySpan<char> text, int start)
    {
        return IsBoundary(text, start) ? start : start + 1;
    }

    /// <summary>Short preview with an ellipsis outside the specified prefix length.</summary>
    public static string Shorten(string text, int limit)
    {
        return text.Length <= limit ? text : text[..PrefixEnd(text, limit)] + "…";
    }
}
