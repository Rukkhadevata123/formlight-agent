using System.Globalization;
using System.Text.RegularExpressions;
using Formlight.Agent.Hosting;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

internal sealed record BuildDiagnostic(string Path, int Line, int? Column, string Severity, string Message)
{
    internal string Citation => $"{Path}:{Line}";
}

// Interpret common compiler locations as candidates, not commands or verified source references.
internal static class BuildDiagnostics
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Msbuild = new(@"^\s*(?<path>.+?)\((?<line>[0-9]+)(?:,(?<col>[0-9]+)(?:,[0-9]+,[0-9]+)?)?\)\s*:\s*(?<severity>fatal error|error|warning|note)\b(?<message>.*)$", Options);
    private static readonly Regex Clang = new(@"^\s*(?<path>.+?):(?<line>[0-9]+)(?::(?<col>[0-9]+))?:\s*(?<severity>fatal error|error|warning|note)\b(?<message>.*)$", Options);
    private static readonly Regex Cmake = new(@"^\s*CMake (?<severity>Error|Warning)(?: \([^)]+\))? at (?<path>.+?):(?<line>[0-9]+)(?: \([^)]+\))?:\s*(?<message>.*)$", Options);

    internal static BuildDiagnostic[] Parse(string root, string workdir, string? log)
    {
        if (string.IsNullOrEmpty(log))
            return [];
        var items = new List<BuildDiagnostic>();
        using var reader = new StringReader(log.Length > 65536 ? log[..65536] : log);
        while (reader.ReadLine() is { } raw && items.Count < 32)
        {
            if (raw.Length > 4096)
                continue;
            var line = raw.TrimEnd();
            var match = Msbuild.Match(line);
            if (!match.Success)
                match = Clang.Match(line);
            if (!match.Success)
                match = Cmake.Match(line);
            if (!match.Success || !int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
                continue;
            var column = int.TryParse(match.Groups["col"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var col) && col > 0 ? col : (int?)null;
            var path = Relative(root, workdir, match.Groups["path"].Value.Trim());
            if (path is null)
                continue;
            var item = new BuildDiagnostic(path, number, column, match.Groups["severity"].Value.ToLowerInvariant(), match.Groups["message"].Value.TrimStart(' ', ':'));
            if (!items.Contains(item))
                items.Add(item);
        }
        return [.. items];
    }

    private static string? Relative(string root, string workdir, string path)
    {
        try
        {
            var input = path.Replace('\\', '/');
            if (input.StartsWith("//", StringComparison.Ordinal) || input.Any(char.IsControl) || input.Split('/').Contains(".."))
                return null;
            if (!OperatingSystem.IsWindows() && input.Contains(':'))
                return null;
            var full = Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) :
                Path.GetFullPath(input, Path.GetFullPath(workdir, root));
            if (!ProjectWorkspace.ContainsPath(root, full))
                return null;
            var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
            return SourceReference.Parse(relative).Path;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException or InvalidDataException)
        {
            return null;
        }
    }
}
