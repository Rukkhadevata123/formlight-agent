using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models.Responses;

// Variable bodies share a budget. Receipts, omission ranges and call IDs are measured again
// with the full SDK request and must survive even when a body gets no space.
internal sealed class ToolOutputs
{
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] Fields = ["stdout", "stderr", "content", "diff"];
    private readonly CancellationToken _token;
    private readonly Body[] _bodies;
    internal List<DiffRange> Diffs { get; } = [];
    internal OutputCoverage Coverage { get; }
    internal int Spent { get; private set; }

    private sealed record Field(string Name, string Value, int Tokens);
    private sealed class Body(ToolExchange exchange)
    {
        internal ToolExchange Exchange => exchange;
        internal string Text => exchange.Result.CompactContent ?? exchange.Result.Content;
        internal int Weight { get; } = exchange.Call.Name is "apply_patch" or "read_output" or "read_skill" || Important(exchange)
            ? 2 : 1;
        internal JsonObject? Root { get; set; }
        internal Field[] Fields { get; set; } = [];
        internal bool ReusedPage { get; set; }
        internal bool CompleteRead { get; set; }
        internal int Limit { get; set; }
    }

    internal ToolOutputs(ToolExchange[] exchanges, HarnessPolicy policy, int budget, OutputCoverage? previous,
        CancellationToken token, bool synthesis = false)
    {
        _token = token;
        Coverage = previous?.Fork() ?? new();
        _bodies = new Body[exchanges.Length];
        foreach (var (index, exchange) in exchanges.Index())
        {
            token.ThrowIfCancellationRequested();
            var body = _bodies[index] = new(exchange);
            if (!body.Text.StartsWith('{') || exchange.Result.OutputId is null && exchange.Call.Name != "read_output")
                continue;
            body.Root = JsonNode.Parse(body.Text)!.AsObject();
            if (body.Root["data"] is not JsonObject data)
                continue;
            if (exchange.Call.Name == "read_output" && Coverage.ReusePage(data))
            {
                body.ReusedPage = true;
                continue;
            }
            var max = body.Weight == 1 ? policy.ToolItemTokens : policy.PriorityToolTokens;
            body.Fields = [.. Fields.Where(name => data[name] is JsonValue)
                .Select(name =>
                {
                    var value = data[name]!.GetValue<string>();
                    return new Field(name, value, Cost(value, max, token));
                }).OrderBy(field => field.Tokens)];
            var demand = body.Fields.Sum(f => f.Tokens);
            if (data["changes"] is JsonArray changes)
                demand += InputTokenEstimate.CountText(changes.ToJsonString(), max, token);
            body.Limit = Math.Min(max, demand);
            body.CompleteRead = exchange.Call.Name == "read_file" && demand <= max && data["truncated"]?.GetValue<bool>() == false;
        }

        Allocate(budget, synthesis);
    }

    internal static bool Important(ToolExchange exchange)
    {
        return exchange.Call.Name == "commit_patch" || exchange.Result.Status != ToolStatus.Completed ||
            exchange.Result.HistorySummary is not null ||
            exchange.Result.Observation is ToolObservation.Command { Verify: true } or ToolObservation.Command { ExitCode: not 0 };
    }

    private void Allocate(int budget, bool synthesis)
    {
        // Many historical pages may point back to a single file. Fully cover short sources
        // before paying for their pages, leaving at least half for diagnostics and other results.
        var pending = _bodies;
        if (synthesis && _bodies.Sum(b => b.Limit) > budget)
        {
            var pool = budget / 2;
            foreach (var read in _bodies.Where(b => b.CompleteRead).Reverse().OrderBy(b => b.Limit))
            {
                if (read.Limit <= pool)
                    pool -= read.Limit;
                else
                    read.CompleteRead = false;
            }
            pending = [.. _bodies.Where(b => !b.CompleteRead)];
            budget -= budget / 2 - pool;
        }

        // Satisfy small results first, then divide the remaining tokens by weight.
        // Allocate before rendering so a short result at the end can benefit the first.
        var weight = pending.Sum(body => body.Weight);
        foreach (var body in pending.OrderBy(body => 2 * body.Limit / body.Weight))
        {
            var share = budget * body.Weight / weight;
            if (body.Limit > share)
            {
                foreach (var item in pending)
                    item.Limit = Math.Min(item.Limit, budget * item.Weight / weight);
                break;
            }
            weight -= body.Weight;
            budget -= body.Limit;
        }
    }

    internal (string Text, string? Note) Render(int index, bool historical = false)
    {
        _token.ThrowIfCancellationRequested();
        var body = _bodies[index];
        var (call, result) = body.Exchange;
        if (body.Root is not { } root || root["data"] is not JsonObject data)
            return (body.Text, result.RetrievalNote);

        List<string> notes = [];
        if (result.CompactContent is not null)
            notes.Add("已省略与预演重复的差异");
        if (data["outputTruncated"]?.GetValue<bool>() == true || data["truncated"]?.GetValue<bool>() == true)
        {
            notes.Add(data["captureIncomplete"]?.GetValue<bool>() == false
                ? "执行回执已截断，本机已补全" : "执行端已截断，未采集部分不可补读");
        }

        var page = call.Name == "read_output";
        var remaining = body.Limit;
        var omitted = new JsonArray();
        if (body.ReusedPage || page && Coverage.ReusePage(data))
        {
            notes.Add($"已发送 {data["field"]}[{data["start"]}..{data["end"]})，省略重复正文");
            return Rendered();
        }
        if (call.Name == "read_file" && body.Fields is [{ Name: "content" } file] &&
            Coverage.ReuseLines(data, file.Value, remaining, _token))
        {
            Spent += Cost(data["content"]!.GetValue<string>(), remaining, _token);
            notes.Add("已省略与先前读取相同的行");
            return Rendered();
        }

        remaining -= ProjectChanges(data, body.Fields.Length == 0 ? remaining : remaining / 2, omitted, notes);
        foreach (var (position, field) in body.Fields.Index())
        {
            var (name, value, _) = field;
            var limit = remaining / (body.Fields.Length - position);
            var (head, tail, cost) = Fit(field, limit, page);
            remaining -= cost;
            if (page && head == 0 && tail > 0)
            {
                data.Remove(name);
                data["contentOmitted"] = true;
                if (historical)
                {
                    notes.Add($"历史补读页正文已省略 · {data["field"]}[{data["start"]}..{data["end"]})");
                }
                else
                {
                    var start = data["start"]!.GetValue<int>();
                    data["end"] = start;
                    data["nextOffset"] = start;
                    data["hint"] = "No text fits. Request fewer pages in one batch.";
                    notes.Add("补读页预算不足，游标未前移");
                }
                return Rendered();
            }
            if (head < tail)
            {
                if (page)
                    ShortenPage(data, value, head, notes);
                else
                    remaining -= Omit(data, name, value, head, tail, omitted, notes, remaining);
            }
            if (result.OutputId is { } id)
            {
                Remember(id, name, 0, head, value.Length);
                Remember(id, name, tail, value.Length, value.Length);
                if (call.Name == "read_file" && head == tail)
                    Coverage.RememberFile(data, result);
            }
        }
        if (page)
        {
            Remember(data["outputId"]!.GetValue<Guid>(), data["field"]!.GetValue<string>(),
                data["start"]!.GetValue<int>(), data["end"]!.GetValue<int>(), data["total"]!.GetValue<int>());
        }
        if (omitted.Count > 0)
        {
            root["outputId"] = result.OutputId;
            root["omitted"] = omitted;
            root["contextTruncated"] = true;
        }
        Spent += body.Limit - remaining;
        return Rendered();

        (string, string?) Rendered()
        {
            return (root.ToJsonString(Plain), notes.Count == 0 ? null : string.Join("，", notes));
        }
    }

    private void Remember(Guid id, string field, int start, int end, int total)
    {
        if (start >= end)
            return;
        Coverage.Remember(id, field, start, end);
        if (field == "diff")
            Diffs.Add(new(id, start, end, total));
    }

    private int ProjectChanges(JsonObject data, int limit, JsonArray omitted, List<string> notes)
    {
        if (data["changes"] is not JsonArray changes)
            return 0;
        var index = changes.ToJsonString();
        var cost = InputTokenEstimate.CountText(index, limit, _token);
        if (cost <= limit)
            return cost;
        data["changeCount"] = changes.Count;
        data.Remove("changes");
        omitted.Add(new JsonObject { ["field"] = "changes", ["start"] = 0, ["end"] = index.Length });
        notes.Add($"模型输入省略 changes[0..{index.Length})");
        return 0;
    }

    private static void ShortenPage(JsonObject data, string value, int kept, List<string> notes)
    {
        var start = data["start"]!.GetValue<int>();
        data["content"] = value[..kept];
        data["end"] = start + kept;
        data["nextOffset"] = start + kept;
        notes.Add($"补读页缩短至 {data["field"]}[{start}..{start + kept})");
    }

    private int Omit(JsonObject data, string name, string value, int head, int tail, JsonArray omitted,
        List<string> notes, int remaining)
    {
        data[name] = value[..head] + "\n[omitted]\n" + value[tail..];
        var gap = new JsonObject
        {
            ["field"] = name,
            ["start"] = head,
            ["end"] = tail,
            ["total"] = value.Length
        };
        var used = 0;
        if (name is "stdout" or "stderr")
        {
            var diagnostics = new JsonArray();
            var lines = DiagnosticLines(value, head, tail);
            foreach (var (number, line) in lines)
            {
                var cost = Cost(line, remaining - used, _token);
                if (used + cost > remaining)
                    continue;
                diagnostics.Add(new JsonObject { ["line"] = number, ["text"] = line });
                used += cost;
            }
            gap["diagnosticLines"] = new JsonArray([.. lines.Select(item => JsonValue.Create(item.Number))]);
            if (diagnostics.Count > 0)
                gap["diagnostics"] = diagnostics;
        }
        omitted.Add(gap);
        notes.Add($"模型输入省略 {name}[{head}..{tail})");
        return used;
    }

    // Stop counting long fields once the item cannot fit. Escape the inner JSON once.
    internal static int Cost(ReadOnlySpan<char> value, int limit, CancellationToken token)
    {
        Span<char> escaped = stackalloc char[4096];
        var total = 0;
        while (!value.IsEmpty && total <= limit)
        {
            Plain.Encoder!.Encode(value, escaped, out var consumed, out var written);
            total += InputTokenEstimate.CountText(escaped[..written], limit - total, token);
            value = value[consumed..];
        }
        return total;
    }

    private (int Head, int Tail, int Tokens) Fit(Field field, int budget, bool page)
    {
        var value = field.Value;
        if (field.Tokens <= budget)
            return (value.Length, value.Length, field.Tokens);
        if (budget == 0)
            return (0, value.Length, 0);

        // Leave room for a middle diagnostic in a long command log. Pages must be contiguous.
        if (field.Name is "stdout" or "stderr")
            budget -= Math.Min(192, budget / 8);
        var low = 0;
        var high = value.Length;
        var best = (0, value.Length, 0);
        while (high - low > Math.Max(1, low / 32))
        {
            var size = low + (high - low) / 2;
            var prefix = page ? size : size - size / 4;
            var head = Utf16Text.PrefixEnd(value, prefix);
            var tail = Utf16Text.SuffixStart(value, value.Length - (size - prefix));
            if (head == 0)
            {
                low = size;
                continue;
            }
            var cost = Cost(value.AsSpan(0, head), budget, _token);
            cost += Cost(value.AsSpan(tail), budget - cost, _token);
            if (cost <= budget)
            {
                low = size;
                best = (head, tail, cost);
            }
            else
            {
                high = size;
            }
        }
        return best;
    }

    private static List<(int Number, string Text)> DiagnosticLines(string value, int first, int last)
    {
        var matches = new List<(int, string)>();
        var number = 0;
        var start = 0;
        foreach (var line in value.AsSpan().Split('\n'))
        {
            number++;
            var text = value.AsSpan(line);
            if (start >= last || matches.Count == 6)
                break;
            if (start + text.Length > first &&
                (text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("exception", StringComparison.OrdinalIgnoreCase)))
            {
                matches.Add((number, text[..Utf16Text.PrefixEnd(text, Math.Min(text.Length, 240))].TrimEnd().ToString()));
            }
            start += text.Length + 1;
        }
        return matches;
    }
}
