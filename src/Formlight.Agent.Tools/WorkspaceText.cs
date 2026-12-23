namespace Formlight.Agent.Tools;

/// <summary>Shared syntax for file references, workspace tools and pages of stored receipts.</summary>
public static class WorkspaceText
{
    /// <summary>Lexical check only. Execution still validates identity and file access.</summary>
    public static bool ValidPath(string path)
    {
        return PathError(path) is null;
    }

    /// <summary>Source references and discovered paths must not navigate to parent directories.</summary>
    public static bool ValidSourcePath(string path)
    {
        return ValidPath(path) && !path.Split('/').Contains("..") && !path.Any(char.IsControl);
    }

    internal static string? PathError(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || path.StartsWith('/') ||
            path.AsSpan().ContainsAny('\0', '\\', ':'))
        {
            return "Expected a relative path up to 1024 characters with / separators.";
        }
        var depth = 0;
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".")
                continue;
            depth += part == ".." ? -1 : 1;
            if (depth < 0)
                return "Path escapes the workspace.";
        }
        return null;
    }

    /// <summary>One-based inclusive bounds, with an optional open end.</summary>
    public static bool ValidLines(int start, int? end)
    {
        return start >= 1 && (end is null || end >= start);
    }

    /// <summary>Return a half-open character range or (-1, -1) for an unavailable line.</summary>
    public static (int Start, int End) Lines(string text, int first, int? last)
    {
        if (!ValidLines(first, last))
            return (-1, -1);
        var start = 0;
        for (var line = 1; line < first; line++)
        {
            start = text.IndexOf('\n', start) + 1;
            if (start == 0)
                return (-1, -1);
        }
        if (last is null)
            return (start, text.Length);
        var end = start;
        for (var line = first; line <= last; line++)
        {
            if (end >= text.Length)
                return (-1, -1);
            var next = text.IndexOf('\n', end);
            end = next < 0 ? text.Length : next + 1;
        }
        return (start, end);
    }
}
