namespace Formlight.Agent.Web.Components.Transcript;

// A group is a view over adjacent receipts. Never fold a failure or an in-flight call.
internal readonly record struct ToolGroup(ArraySegment<ToolDisplay> Items)
{
    private const int MaxParallelReads = 4;

    internal ToolDisplay First => Items[0];
    internal bool PartialSearch => Items.Any(item => item.PartialSearch);
    internal bool ParallelReadWave => Items.Count > 1 && Items.All(IsParallelRead);

    internal string DurationTooltip => ParallelReadWave
        ? Items.Count <= MaxParallelReads ? "并行波次最长单项耗时" : $"按每波最多 {MaxParallelReads} 项并行估算的分波耗时"
        : "组内各次调用累计耗时";

    internal long? DurationMs
    {
        get
        {
            var any = false;
            long total = 0;
            if (!ParallelReadWave)
            {
                foreach (var item in Items)
                {
                    if (item.Exchange.DurationMs is not { } ms)
                        continue;
                    any = true;
                    total += ms;
                }
                return any ? total : null;
            }
            for (var start = 0; start < Items.Count; start += MaxParallelReads)
            {
                var end = Math.Min(Items.Count, start + MaxParallelReads);
                long? waveMax = null;
                for (var i = start; i < end; i++)
                {
                    if (Items[i].Exchange.DurationMs is { } ms)
                        waveMax = waveMax is { } current ? Math.Max(current, ms) : ms;
                }
                if (waveMax is { } duration)
                {
                    any = true;
                    total += duration;
                }
            }
            return any ? total : null;
        }
    }

    internal string Title
    {
        get
        {
            var firstName = First.Name;
            return ParallelReadWave && Items.Any(item => item.Name != firstName)
                ? $"并行只读 · {Items.Count} 项" + (PartialSearch ? " · 仅部分结果" : "")
                : firstName switch
                {
                    "read_file" => $"查阅文件 · {Items.Count} 次",
                    "find_files" or "search_text" => $"{(firstName == "find_files" ? "查找文件" : "搜索文本")} · {Items.Count} 次" +
                        (PartialSearch ? " · 仅部分结果" : ""),
                    "list_directory" => $"列出目录 · {Items.Count} 次",
                    "read_output" => $"补读 {PageLabel(Items)} · {Items.Count} 段",
                    "read_skill" => $"查阅技能 · {Items.Count} 次",
                    _ => $"已运行 {Items.Count} 条命令"
                };
        }
    }

    private static bool IsParallelRead(ToolDisplay call)
    {
        return call.Name is "read_file" or "find_files" or "search_text" or "list_directory";
    }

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
            var parallelRead = !sidebar && IsParallelRead(first);
            var groupable = first.Name is "read_output" or "read_skill" or "find_files" or "search_text" ||
                !sidebar && (first.Name is "read_file" or "list_directory" or "bash");
            if (groupable && !first.Pending && !first.Attention)
            {
                while (end < calls.Length && !calls[end].Pending && !calls[end].Attention &&
                    (calls[end].Name == first.Name || (parallelRead && IsParallelRead(calls[end]))))
                {
                    end++;
                }
            }
            yield return new(new(calls, i, end - i));
            i = end;
        }
    }
}
