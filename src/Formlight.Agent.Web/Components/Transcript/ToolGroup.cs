namespace Formlight.Agent.Web.Components.Transcript;

// A group is a view over adjacent receipts. Never fold a failure or an in-flight call.
internal readonly record struct ToolGroup(ArraySegment<ToolDisplay> Items)
{
    internal ToolDisplay First => Items[0];
    internal bool PartialSearch => First.Name is "find_files" or "search_text" && Items.Any(item => item.PartialSearch);

    internal string Title => First.Name switch
    {
        "read_file" => $"查阅文件 · {Items.Count} 次",
        "find_files" or "search_text" => $"{(First.Name == "find_files" ? "查找文件" : "搜索文本")} · {Items.Count} 次" +
            (PartialSearch ? " · 仅部分结果" : ""),
        "read_output" => $"补读 {PageLabel(Items)} · {Items.Count} 段",
        "read_skill" => $"查阅技能 · {Items.Count} 次",
        _ => $"已运行 {Items.Count} 条命令"
    };

    private static string PageLabel(ArraySegment<ToolDisplay> calls)
    {
        var label = calls[0].PageLabel;
        return label is not null && calls.All(call => call.PageLabel == label) ? label : "输出";
    }

    internal static IEnumerable<ToolGroup> Collect(ToolDisplay[] calls, bool sidebar = false)
    {
        for (var i = 0; i < calls.Length;)
        {
            var first = calls[i];
            var end = i + 1;
            var groupable = first.Name is "read_output" or "read_skill" or "find_files" or "search_text" ||
                !sidebar && first.Name is "read_file" or "bash";
            if (groupable && !first.Pending && !first.Attention)
            {
                while (end < calls.Length && calls[end].Name == first.Name && !calls[end].Pending && !calls[end].Attention)
                    end++;
            }
            yield return new(new(calls, i, end - i));
            i = end;
        }
    }
}
