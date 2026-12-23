namespace Formlight.Agent.Web.Components.Diagnostics;

internal static class StatusLayout
{
    internal static readonly Dictionary<string, string> Labels = new()
    {
        ["state"] = "运行状态",
        ["time"] = "本轮耗时",
        ["requests"] = "模型请求",
        ["tokens"] = "整轮用量",
        ["input"] = "本次输入估算",
        ["branch"] = "Git 分支或提交",
        ["model"] = "模型",
        ["effort"] = "思考设置",
        ["cache"] = "最近缓存命中",
        ["tools"] = "工具调用",
        ["jobs"] = "活动后台任务"
    };

    internal static readonly string[] Daily = ["state", "time", "requests", "tokens", "input"];
    internal static readonly Dictionary<string, string[]> Presets = new()
    {
        ["精简"] = ["state", "input"],
        ["日常"] = Daily,
        ["诊断"] = ["state", "requests", "time", "input", "tokens", "effort", "cache", "tools", "jobs", "branch", "model"]
    };

    internal static string[] Validate(string[]? fields)
    {
        var known = fields?.Where(f => f is not null && Labels.ContainsKey(f)).Distinct().ToArray();
        return known is { Length: > 0 } ? known : Daily;
    }
}
