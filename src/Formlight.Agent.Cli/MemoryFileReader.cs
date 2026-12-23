using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;

namespace Formlight.Agent.Cli;

/// <summary>Reads lines from named fixtures. A miss never falls back to the host file system.</summary>
public sealed class MemoryFileReader(IReadOnlyDictionary<string, string[]> files) : IAgentTool
{
    private readonly IAgentTool _reader = WorkspaceTools.ReadFile((path, first, end, token) =>
    {
        token.ThrowIfCancellationRequested();
        if (!files.TryGetValue(path, out var lines))
            return Task.FromResult(new ToolResult(ToolStatus.Failed, $"File not found: {path}"));
        if (first > lines.Length)
            return Task.FromResult(new ToolResult(ToolStatus.Failed, $"Line {first} is outside {path}."));

        var last = Math.Min(end ?? lines.Length, lines.Length);
        var content = string.Join('\n', lines, first - 1, last - first + 1);
        return Task.FromResult(new ToolResult(ToolStatus.Completed, content));
    });

    /// <inheritdoc/>
    public ToolDefinition Definition => _reader.Definition;

    /// <inheritdoc/>
    public ToolOperation Prepare(ToolContext context, JsonElement arguments)
    {
        return _reader.Prepare(context, arguments);
    }
}
