using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Execution;

namespace Formlight.Agent.Tools;

public static partial class WorkspaceTools
{
    private const string Scope = " Current workspace only. Skips hidden and private paths, common build folders and files over 256 KiB. " +
        "Use relative directory and optional glob (*.cs or src/**/*.cs). Limit 1..200. Narrow the scope if incomplete.";

    private sealed class FindFilesTool(IWorkspaceSession session) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("find_files",
            "Find files by optional case-insensitive path substring name. Optional max_depth 0..64 (0 for direct files)." + Scope,
            Schema<FileQuery>(), ParallelReadOnly: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var query = ParseQuery<FileQuery>(arguments,
                static q => q with { Name = EmptyToNull(q.Name), Glob = EmptyToNull(q.Glob) },
                static q => q.Validate());
            return async (_, token) =>
            {
                var result = await session.FindFilesAsync(query, token);
                return SearchResult(result, query.GetHashCode(), result.Data is { } files
                    ? new(files.Paths.Length, files.Skipped, files.ScanLimited, files.Truncated, string.Join('\n', files.Paths))
                    : null);
            };
        }
    }

    private sealed class SearchTextTool(IWorkspaceSession session) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("search_text",
            "Find path:line hits for a single-line query (1..512 chars). Default literal, case_sensitive=true. " +
            "Optional regex=true (.NET non-backtracking) and context_lines=0..5. Verify with read_file." + Scope,
            Schema<TextQuery>(), ParallelReadOnly: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var query = ParseQuery<TextQuery>(arguments,
                static q => q with { Glob = EmptyToNull(q.Glob) },
                static q => q.Validate());
            return async (_, token) =>
            {
                var result = await session.SearchTextAsync(query, token);
                return SearchResult(result, query.GetHashCode(), result.Data is { } text
                    ? new(text.Matches.Length, text.Skipped, text.ScanLimited, text.Truncated,
                        string.Join('\n', text.Matches.Select(FormatHit)))
                    : null);
            };
        }

        private static string FormatHit(TextMatch hit)
        {
            var from = hit.StartLine == hit.Line ? "" : $" [from line {hit.StartLine}]";
            var clipped = hit.Clipped ? " [clipped]" : "";
            return $"{hit.Path}:{hit.Line}{from}{clipped}: {hit.Content}";
        }
    }

    private static string? EmptyToNull(string? value)
    {
        return value is "" ? null : value;
    }

    private static T ParseQuery<T>(JsonElement arguments, Func<T, T> normalize, Action<T> validate)
    {
        try
        {
            var query = normalize(arguments.Deserialize<T>(Arguments)!);
            validate(query);
            return query;
        }
        catch (WorkspaceException error)
        {
            throw new ToolArgumentException("arguments", error.Message);
        }
        catch (JsonException)
        {
            throw new ToolArgumentException("arguments", "Check required fields, types and spelling against the tool schema.");
        }
    }

    // Keep counts outside the pageable field. Even a zero-token excerpt must preserve scan completeness.
    private sealed record SearchBody(int Count, int Skipped, bool ScanLimited, bool Truncated, string Content);

    private static ToolResult SearchResult<T>(WorkspaceResult<T> result, int queryHash, SearchBody? body) where T : class
    {
        return new(result.Status, SerializeResult(result, body))
        {
            OutputId = result.CallId,
            Observation = new ToolObservation.Search(queryHash, HashCode.Combine(typeof(T), result.Status, body, result.Error))
        };
    }
}
