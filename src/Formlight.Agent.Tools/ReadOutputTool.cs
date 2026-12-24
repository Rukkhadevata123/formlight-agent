using System.Text.Json;
using Formlight.Agent.Core;

namespace Formlight.Agent.Tools;

public static partial class WorkspaceTools
{
    private sealed record OutputQuery(Guid OutputId, string Field, int? StartLine = null, int? EndLine = null,
        int? Offset = null, int Length = 8192, string? File = null, int? Hunk = null);

    private sealed class ReadOutputTool : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("read_output",
            """
            Page a saved result from this turn. Use output_id from outputId and field stdout, stderr, content,
            diff or changes. Select 1-based inclusive start_line/end_line within the saved field, or for diff
            select file (exact patch path) and optional 1-based hunk. Continue with the same selection and
            offset=nextOffset (absolute UTF-16 units). length defaults to 8192, range 1..8192. Never runs a command.
            """, Schema<OutputQuery>(), ParallelReadOnly: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            if (!arguments.TryGetProperty("output_id", out var id) || id.ValueKind != JsonValueKind.String ||
                !id.TryGetGuid(out var guid) || guid == Guid.Empty)
            {
                throw new ToolArgumentException("output_id", "Copy the exact UUID from a previous outputId in this turn.");
            }
            if (!arguments.TryGetProperty("field", out var field) || field.ValueKind != JsonValueKind.String ||
                field.GetString() is not ("stdout" or "stderr" or "content" or "diff" or "changes"))
            {
                throw new ToolArgumentException("field", "Use stdout, stderr, content, diff or changes.");
            }

            var query = arguments.Deserialize<OutputQuery>(Arguments)!;
            if (query.Length is < 1 or > 8192)
                throw new ToolArgumentException("length", "Use 1..8192 UTF-16 units.");
            if (query.Offset < 0)
                throw new ToolArgumentException("offset", "Use a non-negative offset or nextOffset from the previous page.");
            if (!WorkspaceText.ValidLines(query.StartLine ?? 1, query.EndLine))
                throw new ToolArgumentException("start_line/end_line", "Use positive inclusive line numbers in ascending order.");
            if (query.Hunk <= 0 || query.Hunk.HasValue && query.File is null ||
                query.File is not null && (query.Field != "diff" || query.StartLine.HasValue || query.EndLine.HasValue))
            {
                throw new ToolArgumentException("file/hunk", "Use a diff file with optional positive hunk, without line numbers.");
            }
            if (query.File is not null)
                ValidatePath(query.File);
            return (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                var result = Read(context, query);
                return Task.FromResult(result.Observation is not null ? result : result with
                {
                    Observation = new ToolObservation.Read($"{query.OutputId}/{query.Field}", query.Offset ?? 0, null,
                        HashCode.Combine(query, result.Status))
                });
            };
        }

        private static ToolResult Read(ToolContext context, OutputQuery query)
        {
            // Only already filtered receipts in prior batches are addressable. No filesystem or external ID lookup.
            var source = context.History.SelectMany(s => s.Exchanges).FirstOrDefault(e => e.Result.OutputId == query.OutputId);
            if (source is null || !source.Result.Content.StartsWith('{'))
                return new(ToolStatus.Failed, "Unknown output in this turn.");
            var data = JsonElement.Parse(source.Result.Content).GetProperty("data");
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(query.Field, out var field))
                return new(ToolStatus.Failed, "Field unavailable in this output.");
            var text = query.Field == "changes" ? field.GetRawText() : field.GetString()!;
            var (first, last) = query.File is not null
                ? FileRange(text, data.GetProperty("changes"), query.File, query.Hunk)
                : WorkspaceText.Lines(text, query.StartLine ?? 1, query.EndLine);
            var start = query.Offset ?? first;
            if (first < 0 || start < first || start >= last || !Utf16Text.IsBoundary(text, start))
                return new(ToolStatus.Failed, "Range unavailable in the saved output. Check file, hunk, line or UTF-16 offset.");
            var end = Math.Min(last, start + query.Length);
            if (!Utf16Text.IsBoundary(text, end))
                end--;
            if (end == start)
                return new(ToolStatus.Failed, "Use length >= 2 to read a UTF-16 surrogate pair.");
            var page = new
            {
                query.OutputId,
                query.Field,
                start,
                end,
                rangeEnd = last,
                total = text.Length,
                nextOffset = end < last ? end : (int?)null,
                content = text[start..end]
            };
            return new(ToolStatus.Completed, JsonSerializer.Serialize(new
            {
                callId = Guid.NewGuid(),
                outcome = "Completed",
                cleanup = "Complete",
                data = page
            }, ToolJson))
            {
                SkillSource = source.Result.SkillSource,
                Observation = new ToolObservation.Page(query.OutputId, query.Field, start, end)
            };
        }

        // Execution quotes paths and every source line. Only structural headers start with these prefixes.
        private static (int Start, int End) FileRange(string diff, JsonElement changes, string file, int? hunk)
        {
            var start = 0;
            foreach (var change in changes.EnumerateArray())
            {
                start = diff.IndexOf("\n# action: ", start, StringComparison.Ordinal) + 1;
                if (start == 0)
                    break;
                var summary = change.GetProperty("summary");
                if (!summary.GetProperty("path").ValueEquals(file) &&
                    !(summary.TryGetProperty("moveTo", out var moved) && moved.ValueEquals(file)))
                {
                    continue;
                }

                var end = diff.IndexOf("\n# action: ", start, StringComparison.Ordinal) + 1;
                if (end == 0)
                    end = diff.Length;
                if (hunk is null)
                    return (start, end);
                for (var i = 0; i < hunk; i++)
                {
                    start = diff.IndexOf("\n@@ ", start, end - start, StringComparison.Ordinal) + 1;
                    if (start == 0)
                        return (-1, -1);
                }
                var next = diff.IndexOf("\n@@ ", start, end - start, StringComparison.Ordinal) + 1;
                return (start, next > 0 ? next : end);
            }
            return (-1, -1);
        }
    }
}
