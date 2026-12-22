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
    internal string? Reference => Record.Target.Branch ?? Record.Target.Commit;
    internal string Model { get; }

    internal TurnDetails(TurnRecord record, bool running = false)
    {
        Record = record;
        Model = record.Model?.Split(" · ").ElementAtOrDefault(1) ?? record.Model ?? "模型未知";
        Steps = [.. record.Result.Steps.Select((step, index) => step.Exchanges.Select((exchange, n) =>
            new ToolDisplay(exchange, $"tool-{record.TurnId:N}-{index}-{n}",
                running && index + 1 == record.Result.RequestNumber)).ToArray())];
        Calls = [.. Steps.SelectMany(s => s)];
        Usage = record.Result.TotalUsage();
        Status = running ? "进行中" : record.NeedsReview ? "待核实" : record.Result.Status switch
        {
            TurnStatus.Completed => "已完成",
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
    internal string? Output { get; }
    internal string? Error { get; }
    internal string? Receipt { get; }
    internal PatchApplyResult? Patch { get; }
    internal string Icon => Name switch
    {
        "read_file" => "search",
        "apply_patch" => "stack",
        _ => "terminal"
    };

    internal ToolDisplay(ToolExchange exchange, string anchor, bool activeBatch)
    {
        Exchange = exchange;
        Anchor = anchor;
        var (call, result) = exchange;
        var args = JsonElement.Parse(call.Arguments);
        Argument = Name switch
        {
            "bash" or "start_job" => args.GetProperty("command").GetString()!,
            "read_file" => args.GetProperty("path").GetString()!,
            "apply_patch" => (args.GetProperty("dry_run").GetBoolean() ? "预演 " : "写入 ") + args.GetProperty("patch").GetString(),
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
        }
        else if (Name == "apply_patch" && data.TryGetProperty("diff", out _))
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
            Status += " · 截断";
            Attention = true;
        }
    }
}
