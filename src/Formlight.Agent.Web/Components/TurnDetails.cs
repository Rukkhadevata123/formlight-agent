using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Execution.Patching;

namespace Formlight.Agent.Web.Components;

/// <summary>One checkpoint shared by the transcript, inspector and status line.</summary>
public sealed class TurnDetails
{
    internal TurnRecord Record { get; }
    internal ToolDisplay[][] Steps { get; }
    internal ToolDisplay[] Calls { get; }
    internal (long Input, long Output)? Usage { get; }
    internal string Status { get; }
    internal RequestDiagnostics? LastRequest => Record.Result.Diagnostics?.Requests.LastOrDefault();
    internal (int Number, TokenUsage Usage)? LastReport { get; }
    internal TokenUsage? LastUsage => LastReport?.Usage;
    internal string RequestCount => Record.Result.Diagnostics is { } metrics
        ? $"{Record.Result.RequestNumber}/{metrics.Limit}" : Record.Result.RequestNumber.ToString();

    internal TokenUsage? UsageAt(int number)
    {
        return Record.Result.UsageAt(number);
    }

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
        Model = record.Model?.Split(" · ") switch
        {
            [_, var name, _, var preset] => $"{name} / {preset}",
            [_, var name, ..] => name,
            _ => record.Model ?? "模型未知"
        };
        Steps = new ToolDisplay[record.Result.Steps.Length][];
        foreach (var (index, step) in record.Result.Steps.Index())
        {
            // Completed, immutable receipts can outlive a progress update. Patch coverage changes with later requests.
            if (previous is not null && previous.Record.TurnId == record.TurnId && index < previous.Steps.Length &&
                ReferenceEquals(previous.Record.Result.Steps[index], step) &&
                previous.Steps[index].All(tool => !tool.Pending && tool.Patch is null))
            {
                Steps[index] = previous.Steps[index];
                continue;
            }
            Steps[index] = [.. step.Exchanges.Select((exchange, n) => new ToolDisplay(exchange,
                $"tool-{record.TurnId:N}-{index}-{n}", running && index + 1 == record.Result.RequestNumber))];
        }
        Calls = [.. Steps.SelectMany(s => s)];
        foreach (var (index, batch) in Steps.Index())
        {
            foreach (var call in batch.Where(c => c.Patch is not null))
            {
                var preview = call.Patch!.DryRun;
                if ((preview ? call.CallId : call.PreviewId) is not { } id)
                    continue;
                if (!preview && call.Exchange.Result.CompactContent is not null)
                    call.PreviewAnchor = Calls.FirstOrDefault(c => c.Patch?.DryRun == true && c.CallId == id)?.Anchor;
                var spans = record.Result.VisibleDiff(id, preview ? Steps.Length : index + 1);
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
        Usage = record.Result.TotalUsage();
        for (var n = record.Result.RequestNumber; n > 0; n--)
        {
            if (UsageAt(n) is { } usage)
            {
                LastReport = (n, usage);
                break;
            }
        }
        Status = running ? "进行中" : record.NeedsReview ? "待核实" : record.Result.Status switch
        {
            TurnStatus.Completed => "已回复",
            _ when record.Result.StopReason is StopReason.TurnTimeout or StopReason.RequestTimeout or
                StopReason.StreamIdle or StopReason.TransportTimeout => "已超时",
            TurnStatus.Cancelled => "已取消",
            TurnStatus.Interrupted => "已中断",
            TurnStatus.InvalidResponse => "响应异常",
            TurnStatus.RequestLimit => "达到请求上限",
            _ => record.Result.Status.ToString()
        };
    }
}

/// <summary>A tool result as recorded, without inferring success from the transport alone.</summary>
public sealed class ToolDisplay
{
    internal ToolExchange Exchange { get; }
    internal string Anchor { get; }
    internal string Name => Exchange.Call.Name;
    internal string Argument { get; }
    internal string Summary { get; }
    internal string Status { get; }
    internal bool Pending { get; }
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
        "read_file" or "read_output" or "read_skill" => "search",
        "apply_patch" or "commit_patch" => "stack",
        _ => "terminal"
    };

    internal ToolDisplay(ToolExchange exchange, string anchor, bool activeBatch)
    {
        Exchange = exchange;
        Anchor = anchor;
        var (call, result) = exchange;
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
        if (Name == "commit_patch")
            PreviewId = args.GetProperty("preview_id").GetGuid();
        Argument = Name switch
        {
            "bash" or "start_job" => args.GetProperty("command").GetString()!,
            "read_file" => args.GetProperty("path").GetString()!,
            "read_skill" => result.SkillSource ?? call.Arguments,
            "apply_patch" => args.GetProperty("patch").GetString()!,
            "commit_patch" => $"预演编号 {PreviewId}",
            _ => call.Arguments
        };
        Summary = Argument.Length <= 180 ? Argument : Argument[..(char.IsHighSurrogate(Argument[179]) ? 179 : 180)] + "…";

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
            if (Name == "read_output")
                Summary = $"{data.GetProperty("field")} [{data.GetProperty("start")}, {data.GetProperty("end")})";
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
