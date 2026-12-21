using System.Text.Json;
using Formlight.Agent.Core;

namespace Formlight.Agent.Cli;

/// <summary>Reads lines from named fixtures. A miss never falls back to the host file system.</summary>
public sealed class MemoryFileReader(IReadOnlyDictionary<string, string[]> files) : IAgentTool
{
    /// <inheritdoc/>
    public ToolDefinition Definition { get; } = new(
        "read_file", "Read a named file. Supply path and optional 1-based, inclusive start_line and end_line.");

    /// <inheritdoc/>
    public ToolOperation Prepare(JsonElement arguments)
    {
        // JsonElement decodes escaped strings lazily. Invalid UTF-16 can surface
        // when reading a property name or value after the JSON itself parsed.
        try
        {
            return Bind(arguments);
        }
        catch (InvalidOperationException error)
        {
            throw new JsonException("Invalid Unicode in read_file arguments.", error);
        }
    }

    private ToolOperation Bind(JsonElement arguments)
    {
        string? path = null;
        int? start = null;
        int? end = null;
        foreach (var field in arguments.EnumerateObject())
        {
            switch (field.Name)
            {
                case "path" when path is null && field.Value.ValueKind == JsonValueKind.String:
                    path = field.Value.GetString();
                    break;
                case "start_line" when start is null:
                    start = LineNumber(field);
                    break;
                case "end_line" when end is null:
                    end = LineNumber(field);
                    break;
                default:
                    throw new JsonException($"Unknown, duplicate or invalid field '{field.Name}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024)
            throw new JsonException("Expected a non-empty path up to 1024 characters.");
        if (end < start)
            throw new JsonException("end_line must be at least start_line.");

        var first = start ?? 1;

        return token =>
        {
            token.ThrowIfCancellationRequested();
            if (!files.TryGetValue(path, out var lines))
                return Task.FromResult(new ToolResult(ToolStatus.Failed, $"File not found: {path}"));
            if (first > lines.Length)
                return Task.FromResult(new ToolResult(ToolStatus.Failed, $"Line {first} is outside {path}."));

            var last = Math.Min(end ?? lines.Length, lines.Length);
            var content = string.Join('\n', lines, first - 1, last - first + 1);
            return Task.FromResult(new ToolResult(ToolStatus.Completed, content));
        };
    }

    private static int LineNumber(JsonProperty field)
    {
        return field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt32(out var line) && line > 0
            ? line
            : throw new JsonException($"{field.Name} must be a positive integer.");
    }
}
