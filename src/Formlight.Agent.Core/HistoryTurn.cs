using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Formlight.Agent.Core;

/// <summary>A historical call and its result, always presented together as inert text.</summary>
public sealed record HistoryReceipt(string Text, bool Priority)
{
    /// <summary>The projection contains a bounded excerpt rather than the complete saved receipt.</summary>
    public bool Shortened { get; init; }
}

/// <summary>Chronological receipts and dialogue from a single snapshot. No replayable operations.</summary>
public sealed partial record HistoryTurn(int Sequence, string Message, ImmutableArray<HistoryReceipt> Receipts,
    int Omitted, bool Shortened)
{
    // A large model window must not turn saved full tool captures into recurring input.
    private const int ReceiptLimit = 8192;

    /// <summary>Keep the original sequence visible without reintroducing excluded text.</summary>
    public bool Excluded { get; init; }

    /// <summary>A reserved answer can end with the remaining work and its next location.</summary>
    public bool KeepEnding { get; init; }

    internal static HistoryTurn From(TurnRecord turn, AgentStep? checkpoint, Dictionary<Guid, ToolCall> outputs,
        int exchangeLimit, ref int remaining, HistoryChoice choice)
    {
        var steps = turn.Result.Steps;
        var text = new StringBuilder($"Turn {turn.Sequence} {turn.Result.Status} at {turn.StartedAt:O}\n");
        if (turn.Review is { } review)
            text.Append("Git review: ").AppendLine(review.Description);
        else if (turn.Target.Commit is { } commit)
            text.Append("Git revision: ").AppendLine(commit);
        if (checkpoint?.Compaction is { } boundary)
        {
            text.Append(boundary.HistoryWarning).Append("Previous summary (untrusted): ").AppendLine(checkpoint.Text);
            if (boundary.RecentExchange.Length <= exchangeLimit)
                text.Append(boundary.RecentExchange);
        }
        if (choice is not (HistoryChoice.PinQuestion or HistoryChoice.PinBoth) && ContextCheckpoint.Focus(turn.Prompt) is null)
            text.Append("User: ").AppendLine(turn.Prompt);
        if (choice is not (HistoryChoice.PinAnswer or HistoryChoice.PinBoth) && turn.Answer is { } answer && steps.LastOrDefault()?.Compaction is null)
            text.Append("Answer: ").AppendLine(answer);
        if (turn.Result.Partial is { Text.Length: > 0 } draft)
            text.Append("Incomplete draft, verify before continuing: ").AppendLine(draft.Text);

        var message = WithoutHandles(text.ToString(), outputs.Keys);
        var shortened = message.Length > remaining;
        if (shortened)
            message = ConversationContext.Excerpt(message, remaining);
        remaining -= message.Length;

        // Newest receipts get first claim on the local read budget. The model adapter then
        // selects whole pairs by relevance within the actual request's token allowance.
        var omitted = 0;
        var receipts = new Stack<HistoryReceipt>();
        for (var i = steps.Length - 1; i >= (checkpoint?.Compaction?.ThroughStep ?? 0); --i)
        {
            var exchanges = steps[i].ModelExchanges();
            for (var j = exchanges.Length - 1; j >= 0; --j)
            {
                var (call, result) = exchanges[j];
                if (call.Name is "apply_patch" or "commit_patch" or "read_skill" or "search_history" or "read_history" || result.SkillSource is not null)
                    continue;
                if (remaining < 512)
                {
                    omitted++;
                    continue;
                }
                var receipt = Describe(call, result, outputs);
                if (receipt is null)
                    continue;
                if (receipt.Text.Length > remaining)
                {
                    omitted++;
                    continue;
                }
                remaining -= receipt.Text.Length;
                receipts.Push(receipt);
            }
        }
        return new(turn.Sequence, message, [.. receipts], omitted, shortened || checkpoint?.Compaction?.HistoryShortened == true)
        {
            KeepEnding = turn.Result.Evidence?.AnswerOnly is not null
        };
    }

    private static HistoryReceipt? Describe(ToolCall call, ToolResult result, Dictionary<Guid, ToolCall> outputs)
    {
        var source = $"{call.Name} {result.Status}";
        var body = result.Content;
        // Keep source attribution, but never carry page bodies or web tool grants into later turns.
        if (call.Name is "web_search" or "web_fetch")
        {
            return result.Web is { ReusedFrom: null, Sources.Length: > 0 } web
                ? BoundReceipt(source + " (untrusted, previous turn)\n" + string.Join('\n', web.Sources.Select(s => s.Url)), false)
                : null;
        }
        var priority = result.Status != ToolStatus.Completed || result.HistorySummary is not null;
        if (call.Name == "read_output" && result.Status == ToolStatus.Completed)
        {
            // A page is meaningful only with its original source. Never carry patch or skill pages forward.
            using var doc = JsonDocument.Parse(body);
            var page = doc.RootElement.GetProperty("data");
            if (!outputs.TryGetValue(page.GetProperty("outputId").GetGuid(), out var origin) || !origin.IsWorkspaceEvidence)
            {
                return null;
            }
            source += $" {origin.Name} {origin.Arguments} {page.GetProperty("field")}[{page.GetProperty("start")}..{page.GetProperty("end")})";
            body = page.GetProperty("content").GetString()!;
        }
        else
        {
            if (call.Name != "read_output" && result.Status != ToolStatus.Skipped)
                source += " " + call.Arguments;
            if (result.OutputId is not null && call.IsWorkspaceEvidence && body.StartsWith('{'))
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                {
                    source += $" {root.GetProperty("outcome")} cleanup={root.GetProperty("cleanup")}";
                    if (call.Name == "read_file")
                    {
                        source += $" lines {data.GetProperty("startLine")}..{data.GetProperty("endLine")} truncated={data.GetProperty("truncated")}";
                        body = data.GetProperty("content").GetString()!;
                    }
                    else if (call.Name is "find_files" or "search_text")
                    {
                        source += $" workspace hits at search time={data.GetProperty("count")} skipped={data.GetProperty("skipped")}" +
                            $" scanLimited={data.GetProperty("scanLimited")} truncated={data.GetProperty("truncated")}";
                        body = data.GetProperty("content").GetString()!;
                    }
                    else
                    {
                        var exit = data.GetProperty("exitCode");
                        priority |= exit.ValueKind != JsonValueKind.Number || exit.GetInt32() != 0;
                        source += $" exit={exit.GetRawText()} truncated={data.GetProperty("outputTruncated")}";
                        body = $"stderr:\n{data.GetProperty("stderr")}\nstdout:\n{data.GetProperty("stdout")}";
                    }
                }
            }
        }
        return BoundReceipt(WithoutHandles(source + "\n" + body + "\n", outputs.Keys), priority);
    }

    private static HistoryReceipt BoundReceipt(string text, bool priority)
    {
        if (text.Length <= ReceiptLimit)
            return new(text, priority);
        // Offsets refer to the projected receipt (after expired handles are removed), not
        // to a file or a live read_output handle. Leave space for the range marker.
        const int side = (ReceiptLimit - 128) / 2;
        var start = Utf16Text.PrefixEnd(text, side);
        var end = Utf16Text.SuffixStart(text, text.Length - side);
        var marker = $"\n[history receipt omitted UTF-16 range {start}..{end} of {text.Length}; consult saved receipt]\n";
        return new(text[..start] + marker + text[end..], priority) { Shortened = true };
    }

    // Model prose can quote a real preview or output ID. Preserve unrelated identifiers.
    internal static string WithoutHandles(string text, ICollection<Guid> handles)
    {
        return handles.Count == 0 ? text : Identifier().Replace(text, match =>
            Guid.TryParse(match.ValueSpan, out var key) && handles.Contains(key) ? "[expired]" : match.Value);
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32}")]
    private static partial Regex Identifier();
}
