using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models;

// Allocate the variable bodies separately from receipts, which must survive even a tiny budget.
// The SDK request, including every status, identifier and omission marker, is measured again as a whole.
internal sealed class ToolOutputs(ToolExchange[] exchanges, HarnessPolicy policy, bool reduced, CancellationToken token)
{
    // Plain tool text inside an SDK string. The SDK handles escaping for the actual transport.
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] Fields = ["stdout", "stderr", "content", "diff"];
    private readonly int _weight = exchanges.Sum(Weight);
    private readonly int _budget = policy.ToolBatchTokens / (reduced ? 4 : 1);
    internal List<DiffRange> Diffs { get; } = [];

    private static int Weight(ToolExchange exchange)
    {
        return exchange.Call.Name is "apply_patch" or "commit_patch" or "read_output" or "read_skill" ||
            exchange.Result.Status != ToolStatus.Completed ||
            exchange.Result.Observation is ToolObservation.Command { Verify: true } or ToolObservation.Command { ExitCode: not 0 }
            ? 2 : 1;
    }

    internal (string Text, string? Note) Render(ToolExchange exchange, bool historical = false)
    {
        token.ThrowIfCancellationRequested();
        var (call, result) = exchange;
        var text = result.CompactContent ?? result.Content;
        if (!text.StartsWith('{') || result.OutputId is null && call.Name != "read_output")
            return (text, null);
        var root = JsonNode.Parse(text)!.AsObject();
        if (root["data"] is not JsonObject data)
            return (text, null);

        List<string> notes = [];
        if (result.CompactContent is not null)
            notes.Add("已省略与预演重复的差异");
        if (data["outputTruncated"]?.GetValue<bool>() == true || data["truncated"]?.GetValue<bool>() == true)
        {
            notes.Add(data["captureIncomplete"]?.GetValue<bool>() == false
                ? "执行回执已截断，本机已补全" : "执行端已截断，未采集部分不可补读");
        }

        var weight = Weight(exchange);
        var itemLimit = weight == 1 ? policy.ToolItemTokens : policy.PriorityToolTokens;
        var remaining = Math.Min(itemLimit, _budget * weight / _weight);
        var omitted = new JsonArray();
        var page = call.Name == "read_output";
        var fields = Fields.Where(name => data[name] is JsonValue)
            .Select(name => (Name: name, Value: data[name]!.GetValue<string>())).OrderBy(p => p.Value.Length).ToArray();
        remaining -= ProjectChanges(data, fields.Length == 0 ? remaining : remaining / 2, omitted, notes);

        foreach (var (index, field) in fields.Index())
        {
            var (name, value) = field;
            var limit = remaining / (fields.Length - index);
            var cap = page ? 8192 : 4096;
            var (head, tail, cost) = Fit(value, limit, cap, page);
            remaining -= cost;
            if (page && head == 0 && tail > 0)
            {
                if (!historical)
                    throw new InvalidDataException("Insufficient input budget for an output page. Request fewer pages together.");
                // The page was already delivered. Preserve its original extent, never claim fresh coverage.
                data.Remove(name);
                data["contentOmitted"] = true;
                notes.Add($"历史补读页正文已省略 · {data["field"]}[{data["start"]}..{data["end"]})");
                return (root.ToJsonString(Plain), string.Join("，", notes));
            }
            if (head < tail)
            {
                if (page)
                    ShortenPage(data, value, head, notes);
                else
                    Omit(data, name, value, head, tail, omitted, notes);
            }
            if (name == "diff" && result.OutputId is { } id)
            {
                if (head > 0)
                    Diffs.Add(new(id, 0, head, value.Length));
                if (tail < value.Length)
                    Diffs.Add(new(id, tail, value.Length, value.Length));
            }
        }
        if (page && data["field"]!.GetValue<string>() == "diff")
        {
            Diffs.Add(new(data["outputId"]!.GetValue<Guid>(), data["start"]!.GetValue<int>(),
                data["end"]!.GetValue<int>(), data["total"]!.GetValue<int>()));
        }
        if (omitted.Count > 0)
        {
            root["outputId"] = result.OutputId;
            root["omitted"] = omitted;
            root["contextTruncated"] = true;
        }
        return (root.ToJsonString(Plain), notes.Count == 0 ? null : string.Join("，", notes));
    }

    private int ProjectChanges(JsonObject data, int limit, JsonArray omitted, List<string> notes)
    {
        if (data["changes"] is not JsonArray changes)
            return 0;
        var index = changes.ToJsonString();
        var cost = InputTokenEstimate.CountText(index, limit, token);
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

    private static void Omit(JsonObject data, string name, string value, int head, int tail, JsonArray omitted, List<string> notes)
    {
        data[name] = value[..head] + "\n[omitted]\n" + value[tail..];
        var gap = new JsonObject
        {
            ["field"] = name,
            ["start"] = head,
            ["end"] = tail,
            ["total"] = value.Length
        };
        if (name is "stdout" or "stderr")
            gap["diagnosticLines"] = DiagnosticLines(value, head, tail);
        omitted.Add(gap);
        notes.Add($"模型输入省略 {name}[{head}..{tail})");
    }

    private (int Head, int Tail, int Tokens) Fit(string value, int budget, int cap, bool page)
    {
        // Keep pages contiguous so nextOffset can never skip unseen text. Avoid splitting surrogate pairs.
        for (var size = Math.Min(value.Length, cap); size > 0; size /= 2)
        {
            var head = page || size == value.Length ? size : size - size / 4;
            var tail = value.Length - (size - head);
            if (char.IsHighSurrogate(value[head - 1]))
                head--;
            if (tail < value.Length && char.IsLowSurrogate(value[tail]))
                tail++;
            var kept = value[..head] + value[tail..];
            var cost = InputTokenEstimate.CountText(JsonEncodedText.Encode(kept, Plain.Encoder).ToString(), budget, token);
            if (head > 0 && cost <= budget)
                return (head, tail, cost);
        }
        return (0, value.Length, 0);
    }

    // Locations only. The matching line remains in its original stream until requested.
    private static JsonArray DiagnosticLines(string value, int first, int last)
    {
        var matches = new JsonArray();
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
                matches.Add(number);
            }
            start += text.Length + 1;
        }
        return matches;
    }
}
