using System.Text.Json;
using Formlight.Agent.Core;

namespace Formlight.Agent.Tools;

public static partial class WorkspaceTools
{
    private sealed record OutputQuery(Guid OutputId, string Field, int? StartLine = null, int? EndLine = null,
        int? Offset = null, int Length = 4096, string? File = null, int? Hunk = null);

    private sealed class ReadOutputTool : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("read_output",
            """
            Page a saved result from this turn. Use output_id from outputId and field stdout, stderr, content,
            diff or changes. Select 1-based inclusive start_line/end_line within the saved field, or for diff
            select file (exact patch path) and optional 1-based hunk. Continue with the same selection and
            offset=nextOffset (absolute UTF-16 units). length defaults to 4096, range 1..8192. Never runs a command.
            """, Schema<OutputQuery>());

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            var query = arguments.Deserialize<OutputQuery>(Arguments)!;
            if (query.OutputId == Guid.Empty || query.Field is not ("stdout" or "stderr" or "content" or "diff" or "changes")
                || query.Length is < 1 or > 8192 || query.Offset < 0 || query.StartLine <= 0 || query.EndLine < (query.StartLine ?? 1)
                || query.Hunk <= 0 || query.Hunk.HasValue && query.File is null ||
                query.File is not null && (query.Field != "diff" || query.StartLine.HasValue || query.EndLine.HasValue))
            {
                throw new JsonException("Invalid output field or range. Use lines or a diff file/hunk, optionally with an absolute offset.");
            }
            if (query.File is not null)
                ValidatePath(query.File);
            return (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                var result = Read(context, query);
                return Task.FromResult(result with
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
                : Lines(text, query.StartLine ?? 1, query.EndLine);
            var start = query.Offset ?? first;
            if (first < 0 || start < first || start >= last || char.IsLowSurrogate(text[start]))
                return new(ToolStatus.Failed, "Range unavailable in the saved output. Check file, hunk, line or UTF-16 offset.");
            var end = Math.Min(last, start + query.Length);
            if (end < text.Length && char.IsLowSurrogate(text[end]))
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
            { SkillSource = source.Result.SkillSource };
        }

        private static (int Start, int End) Lines(string text, int first, int? last)
        {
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
