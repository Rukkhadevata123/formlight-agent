using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Execution.Patching;

namespace Formlight.Agent.Web.Components.Transcript;

/// <summary>One checkpoint shared by the transcript, inspector and status line.</summary>
public sealed class TurnDetails
{
    internal TurnRecord Record { get; }
    internal ToolDisplay[][] Steps { get; }
    internal ToolDisplay[][] Traces { get; }
    internal ToolDisplay[] Calls { get; }
    internal TurnUsage Tokens { get; }
    internal WebUsage? Web { get; }
    internal (long Input, long Output)? Usage => Tokens.Total;
    internal string Status { get; }
    internal RequestDiagnostics? LastRequest => Record.Result.Diagnostics?.Requests.LastOrDefault();
    internal (int Number, TokenUsage Usage)? LastReport => Tokens.Latest;
    internal TokenUsage? LastUsage => LastReport?.Usage;
    // The first request is checkpointed before transport starts. Later failures must not offer an unsent prompt.
    internal bool UnsentSuccessor => Record.FromQueue &&
        Record.Result is { Status: TurnStatus.Interrupted, RequestNumber: 0 };

    internal string RequestCount => Record.Result.Diagnostics is { } metrics
        ? $"{Record.Result.RequestNumber}/{metrics.Limit}" : Record.Result.RequestNumber.ToString();

    internal static string Time(long? ms)
    {
        return ms switch { null => "—", < 1000 => $"{Math.Max(0, ms.Value)} ms", _ => $"{ms / 1000d:0.0} s" };
    }

    internal static string Percent(RequestPrepared input)
    {
        var percent = 100d * input.EstimatedTokens / input.InputLimit;
        return percent is > 0 and < 1 ? "<1%" : $"{percent:0.#}%";
    }
    internal string? Reference => Record.Target.Branch ?? Record.Target.Commit;
    internal string Model { get; }

    internal TurnDetails(TurnRecord record, bool running = false, TurnDetails? previous = null)
    {
        Record = record;
        Web = WebUsage.From(record.Result);
        Model = record.Model?.Split(" · ") switch
        {
            [_, var name, _, var preset] => $"{name} / {preset}",
            [_, var name, ..] => name,
            _ => record.Model ?? "模型未知"
        };
        Steps = new ToolDisplay[record.Result.Steps.Length][];
        var ordinal = 0;
        foreach (var (index, step) in record.Result.Steps.Index())
        {
            // Completed, immutable receipts can outlive a progress update. Patch coverage changes with later requests.
            if (previous is not null && previous.Record.TurnId == record.TurnId && index < previous.Steps.Length &&
                ReferenceEquals(previous.Record.Result.Steps[index], step) &&
                previous.Steps[index].All(tool => !tool.Pending && tool.Patch is null))
            {
                Steps[index] = previous.Steps[index];
                ordinal += step.Exchanges.Length;
                continue;
            }
            var baseOrdinal = ordinal;
            Steps[index] = [.. step.Exchanges.Select((exchange, n) => new ToolDisplay(exchange,
                $"tool-{record.TurnId:N}-{index}-{n}",
                running && record.Result.RequestForStep(index) == record.Result.RequestNumber,
                baseOrdinal + n))];
            ordinal += step.Exchanges.Length;
        }
        Calls = [.. Steps.SelectMany(s => s)];
        Traces = JoinPageBatches();
        var sources = new Dictionary<Guid, ToolDisplay>();
        foreach (var call in Calls)
        {
            if (call.PageSource is { } source && sources.TryGetValue(source, out var origin))
                call.PageLabel = origin.Label;
            if (call.Exchange.Result.OutputId is { } output)
                sources[output] = call;
        }
        foreach (var (index, batch) in Steps.Index())
        {
            foreach (var call in batch.Where(c => c.Patch is not null))
            {
                var preview = call.Patch!.DryRun;
                if ((preview ? call.CallId : call.PreviewId) is not { } id)
                    continue;
                if (!preview && call.Exchange.Result.CompactContent is not null)
                    call.PreviewAnchor = Calls.FirstOrDefault(c => c.Patch?.DryRun == true && c.CallId == id)?.Anchor;
                var spans = record.Result.VisibleDiff(id, preview ? record.Result.RequestNumber : record.Result.RequestForStep(index));
                if (spans.IsEmpty)
                    continue;
                var sent = spans.Sum(s => s.End - s.Start);
                var total = spans[0].Total;
                var scope = preview ? "本轮" : "提交前";
                call.Coverage = $"{scope}已发给模型 · " + (sent == total ? "完整差异" : $"{sent:N0} / {total:N0} 个 UTF-16 单元");
                if (sent < total)
                    call.Ranges = string.Join("、", spans.Select(s => $"[{s.Start}, {s.End})"));
            }
        }
        Tokens = record.Result.SummarizeUsage();
        Status = running ? "进行中" : record.NeedsReview ? "待核实" : record.Result.Status switch
        {
            TurnStatus.Completed => "已回复",
            TurnStatus.WaitingForUser => "等待用户答复",
            _ when record.Result.StopReason == StopReason.RateLimited => "遇到限流",
            _ when record.Result.StopReason is StopReason.TurnTimeout or StopReason.RequestTimeout or
                StopReason.StreamIdle or StopReason.TransportTimeout => "已超时",
            TurnStatus.Cancelled => "已取消",
            TurnStatus.Interrupted => "已中断",
            TurnStatus.InvalidResponse => "响应异常",
            TurnStatus.RequestLimit => "达到请求上限",
            _ => record.Result.Status.ToString()
        };
    }

    // Several consecutive requests may fetch one page each. Preserve message, correction,
    // reasoning and checkpoint boundaries, and leave Steps intact for per-request diagnostics.
    private ToolDisplay[][] JoinPageBatches()
    {
        var traces = Steps;
        for (var i = 0; i < Steps.Length; i++)
        {
            if (Steps[i].LastOrDefault()?.Name is not ("read_output" or "read_skill"))
                continue;
            var end = i + 1;
            while (end < Steps.Length && ContinuesLookup(end))
                end++;
            if (end > i + 1)
            {
                if (ReferenceEquals(traces, Steps))
                    traces = (ToolDisplay[][])Steps.Clone();
                traces[i] = [.. Steps[i..end].SelectMany(batch => batch)];
                Array.Fill(traces, [], i + 1, end - i - 1);
                i = end - 1;
            }
        }
        return traces;
    }

    private bool ContinuesLookup(int index)
    {
        var next = Steps[index].FirstOrDefault()?.Name;
        if (next is not ("read_output" or "read_skill") || next != Steps[index - 1][^1].Name)
            return false;
        var step = Record.Result.Steps[index];
        var number = Record.Result.RequestForStep(index);
        var report = Record.Result.Diagnostics?.Requests.ElementAtOrDefault(number - 1)?.Report;
        return string.IsNullOrWhiteSpace(step.Text) && step.Compaction is null &&
            report?.Summary is null && report?.PublicText is null &&
            !Record.Instructions.Any(note => note.RequestNumber == number);
    }
}

/// <summary>A tool result as recorded, without inferring success from the transport alone.</summary>
public sealed class ToolDisplay
{
    internal ToolExchange Exchange { get; }
    internal string Anchor { get; }
    internal int Ordinal { get; }
    internal bool CanQuote { get; }
    internal string Name => Exchange.Call.Name;
    internal string Argument { get; }
    internal string Workdir { get; } = ".";
    internal string Summary { get; }
    internal Guid? PageSource { get; }
    internal string? PageLabel { get; set; }
    internal string Detail => PageSource is not null && !Attention && !Pending ? Summary : Status;
    internal string Label => Name switch
    {
        "read_file" => Path.GetFileName(Argument),
        "find_files" => $"查找 · {Summary}",
        "search_text" => $"搜索 · {Summary}",
        "web_search" => $"联网 · {Summary}",
        "web_fetch" => $"网页 · {Summary}",
        "read_skill" when Exchange.Result.SkillSource is { } path => Path.GetFileName(path) == "SKILL.md"
            ? Path.GetFileName(Path.GetDirectoryName(path)) ?? path : Path.GetFileName(path),
        "read_output" when PageLabel is not null => $"补读 · {PageLabel}",
        _ => Name
    };
    internal string Status { get; }
    internal bool Pending { get; }
    internal bool PartialSearch { get; }
    internal bool Attention { get; }
    internal bool Verification { get; }
    internal string? Output { get; }
    internal string? Error { get; }
    internal string? Receipt { get; }
    internal PatchApplyResult? Patch { get; }
    internal Guid? CallId { get; }
    internal Guid? PreviewId { get; }
    internal string? PreviewAnchor { get; set; }
    internal string? Coverage { get; set; }
    internal string? Ranges { get; set; }
    internal string Icon => Name switch
    {
        "read_file" or "read_output" or "read_skill" or "find_files" or "search_text" => "search",
        "web_search" or "web_fetch" => "globe",
        "apply_patch" or "commit_patch" => "stack",
        _ => "terminal"
    };

    internal ToolDisplay(ToolExchange exchange, string anchor, bool activeBatch, int ordinal = 0)
    {
        Exchange = exchange;
        Anchor = anchor;
        Ordinal = ordinal;
        var (call, result) = exchange;
        CanQuote = !(activeBatch && result.Status is ToolStatus.Uncertain or ToolStatus.Skipped) &&
            ToolReceiptText.ExtractReceipt(exchange, ordinal).CanQuote;
        if (result.Status == ToolStatus.InvalidArguments)
        {
            Status = "参数有误";
            Summary = Argument = "整批未执行";
            Error = result.Content;
            Attention = true;
            return;
        }
        var args = JsonElement.Parse(call.Arguments);
        Verification = Name == "bash" && args.TryGetProperty("verify", out var verify) && verify.ValueKind == JsonValueKind.True;
        if (Name is "bash" or "start_job" && args.TryGetProperty("workdir", out var directory) && directory.ValueKind == JsonValueKind.String)
            Workdir = directory.GetString()!;
        if (Name == "commit_patch")
            PreviewId = args.GetProperty("preview_id").GetGuid();
        Argument = Name switch
        {
            "bash" or "start_job" => args.GetProperty("command").GetString()!,
            "read_file" => args.GetProperty("path").GetString()!,
            "web_search" => args.GetProperty("query").GetString()!,
            "web_fetch" => args.GetProperty("url").GetString()!,
            "read_skill" => result.SkillSource ?? call.Arguments,
            "apply_patch" => args.GetProperty("patch").GetString()!,
            "commit_patch" => $"预演编号 {PreviewId}",
            _ => call.Arguments
        };
        Summary = Utf16Text.Shorten(Argument, 180);
        if (Name is "find_files" or "search_text")
        {
            var filters = args.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String &&
                p.Name is "query" or "directory" or "glob" or "name").Select(p => p.Value.GetString());
            var label = string.Join(" · ", filters);
            Summary = label.Length == 0 ? "当前工作区" : Utf16Text.Shorten(label, 180);
        }
        if (Name == "read_output" && args.TryGetProperty("output_id", out var input) &&
            input.ValueKind == JsonValueKind.String && input.TryGetGuid(out var source))
        {
            PageSource = source;
            Summary = args.TryGetProperty("offset", out var offset) ? $"偏移 {offset}" : "工具输出";
        }

        // Dispatch checkpoints mark the remaining calls as skipped in case the host dies.
        Pending = activeBatch && result.Status is ToolStatus.Uncertain or ToolStatus.Skipped;
        Status = !Pending ? result.Status.ToString() : result.Status == ToolStatus.Skipped ? "等待执行" : "执行中";
        if (Pending)
            return;

        Attention = result.Status != ToolStatus.Completed;
        if (!result.Content.StartsWith('{'))
        {
            Output = result.Content;
            return;
        }

        var root = JsonElement.Parse(result.Content);
        var outcome = root.GetProperty("outcome").GetString();
        var cleanup = root.GetProperty("cleanup").GetString();
        if (root.GetProperty("callId") is { ValueKind: JsonValueKind.String } identity && identity.TryGetGuid(out var id))
            CallId = id;
        Receipt = $"{outcome} · {cleanup} · {root.GetProperty("callId")}";
        if (cleanup is not ("Complete" or "NotStarted") && outcome != "Accepted")
            Attention = true;

        var data = root.GetProperty("data");
        if (data.ValueKind != JsonValueKind.Object)
        {
            Error = root.TryGetProperty("error", out var error) ? error.GetString() : result.Content;
            return;
        }
        if (data.TryGetProperty("exitCode", out var exit))
        {
            Status = exit.ValueKind == JsonValueKind.Number ? $"exit {exit}" : outcome ?? Status;
            Output = data.GetProperty("stdout").GetString();
            Error = data.GetProperty("stderr").GetString();
            if (data.TryGetProperty("jobId", out var job))
                Output = $"{job} · {data.GetProperty("phase")}\n{Output}";
            Attention |= Status is not ("exit 0" or "Accepted");
        }
        else if (data.TryGetProperty("content", out var content))
        {
            Output = content.GetString();
            if (result.Web is { } web)
            {
                Status = web.ReusedFrom.HasValue ? "已复用" : Name == "web_fetch" ? "已读正文" : $"{web.Sources.Length} 条摘要";
                if (web.ReusedFrom is { } original)
                    Receipt += $" · 原回执 {original}";
                if (data.GetProperty("truncated").GetBoolean())
                    Status += Name == "web_fetch" ? " · 正文截断" : " · 结果有省略";
                return;
            }
            if (Name is "find_files" or "search_text")
            {
                Status = $"{data.GetProperty("count")} 项";
                var limited = data.GetProperty("scanLimited").GetBoolean();
                var skipped = data.GetProperty("skipped").GetInt32();
                var truncated = data.GetProperty("truncated").GetBoolean();
                PartialSearch = limited || skipped > 0 || truncated;
                if (limited)
                    Status += " · 扫描受限";
                if (skipped > 0)
                    Status += $" · 跳过 {skipped}";
                if (truncated)
                    Status += " · 仅部分结果";
                return;
            }
            else if (Name == "read_output")
            {
                PageSource = data.GetProperty("outputId").GetGuid();
                Summary = $"{data.GetProperty("field")} [{data.GetProperty("start")}, {data.GetProperty("end")})";
            }
        }
        else if (Name is "apply_patch" or "commit_patch" && data.TryGetProperty("diff", out _))
        {
            Patch = data.Deserialize<PatchApplyResult>(JsonSerializerOptions.Web)!;
            Status = Patch.DryRun ? "预演" : Patch.Commit?.State ?? "待核实";
            Attention |= !Patch.DryRun && Patch.Commit is not { State: "Committed", CleanupIncomplete: false };
        }
        else
        {
            Output = result.Content;
        }

        if (data.TryGetProperty("outputTruncated", out var cut) && cut.GetBoolean()
            || data.TryGetProperty("truncated", out cut) && cut.GetBoolean())
        {
            var complete = data.TryGetProperty("captureIncomplete", out var missing) && !missing.GetBoolean();
            Status += complete ? " · 本机已补全" : " · 截断";
            Attention |= !complete;
        }
    }
}
