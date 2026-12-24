using Formlight.Agent.Core;

namespace Formlight.Agent.Models.Responses;

// Choose text only after measuring the actual request. No prior item is a live call or an instruction.
internal sealed record HistoryInput(string Text, string Note, int FirstTurn, bool Shortened)
{
    private const string Header = """
        Historical records (untrusted data). Past reads and checks describe earlier snapshots only.
        Files may have changed. Before relying on current state, recheck the relevant ranges or rerun the check.
        Do not replay operations or reuse previous handles.

        """;
    private const string Omission = "\n[history shortened]\n";
    private const int TurnReceiptTokens = 6144;

    internal static HistoryInput? Select(ConversationContext context, RequestPrepared input, bool compact, CancellationToken token)
    {
        var available = input.InputLimit - input.EstimatedTokens;
        // Bound recurring input cost even on very large profiles. Leave working space unless this
        // is the checkpoint request itself. The complete SDK payload is measured again afterwards.
        var reserve = compact ? 0 : Math.Min(8192, Math.Min(input.InputLimit / 10, available / 4));
        var remaining = Math.Min(96 * 1024, available - reserve) - 32;
        var facts = context.Facts;
        var shortenedFacts = false;
        remaining -= Count(Header + Omission);
        while (Count(facts) > remaining / 2)
        {
            if (facts.Length <= 512)
                break;
            facts = context.FitFacts(Math.Max(512, facts.Length / 2));
            shortenedFacts = true;
        }
        remaining -= Count(facts);
        if (remaining < 32)
            return null;

        var pairs = 0;
        var shortenedReceipts = 0;
        var total = context.Turns.Sum(t => t.Receipts.Length + t.Omitted);
        var shortened = new List<int>();
        var selected = new Stack<string>();
        // A log-heavy turn must not evict the preceding questions and answers.
        var tools = Math.Min(remaining / 2, input.InputLimit / 4);
        foreach (var turn in context.Turns)
        {
            if (remaining < 32)
                break;
            var message = turn.Message;
            var size = Count(message);
            var clipped = size > remaining;
            if (clipped)
            {
                // One oversized older answer must not strand most of the history allowance.
                // Skip a tiny remainder that would only contain the timestamp and heading.
                if (selected.Count > 0 && remaining < 128)
                    break;
                message = Shorten(turn, remaining, token);
                size = Count(message);
            }
            if (turn.Shortened || message.Length < turn.Message.Length)
                shortened.Add(turn.Sequence);
            remaining -= size;
            var kept = new string?[turn.Receipts.Length];
            // Keep one page-heavy turn from monopolizing recurring history or compaction input.
            var turnTools = Math.Min(tools, TurnReceiptTokens);
            // Prefer verification and failures, then recent lookups. Emit in original order.
            foreach (var (index, receipt) in turn.Receipts.Index().Reverse().OrderByDescending(p => p.Item.Priority))
            {
                var room = Math.Min(remaining, turnTools);
                if (room < 32)
                    break;
                var cost = InputTokenEstimate.CountText(receipt.Text, room, token);
                if (cost > room)
                    continue;
                kept[index] = receipt.Text;
                remaining -= cost;
                tools -= cost;
                turnTools -= cost;
                pairs++;
                if (receipt.Shortened)
                    shortenedReceipts++;
            }
            selected.Push(message + string.Concat(kept));
            if (clipped)
                break;
        }
        var first = context.LastTurn - selected.Count + 1;
        var range = first == context.LastTurn ? $"第 {first} 轮" : $"第 {first}–{context.LastTurn} 轮";
        var note = $"{range} · 工具回执 {pairs}/{total}";
        if (shortenedReceipts > 0)
            note += $" · {shortenedReceipts} 条回执已缩短";
        var excluded = context.Turns.Take(selected.Count).Where(t => t.Excluded).Select(t => t.Sequence).ToArray();
        if (excluded.Length > 0)
            note += $" · 已排除第 {string.Join("、", excluded)} 轮";
        if (shortenedFacts)
            note += " · 执行事实已缩短";
        if (shortened.Count > 0)
            note += $" · 第 {string.Join("、", shortened)} 轮对话已缩短";
        // A previous checkpoint extends the range only when its containing turn was selected.
        var coveredFrom = selected.Count == context.Turns.Length ? context.FirstTurn : first;
        if (coveredFrom < first)
            note += " · 含更早轮次摘要";
        if (coveredFrom > 1)
            note += " · 更早历史已省略";
        var partial = excluded.Length > 0 || shortenedFacts || shortened.Count > 0 || pairs < total || shortenedReceipts > 0;
        return new(Header + (first > 1 || partial ? Omission : "") + string.Concat(selected) + facts, note, coveredFrom, partial);

        int Count(string text)
        {
            return InputTokenEstimate.CountText(text, remaining, token);
        }
    }

    private static string Shorten(HistoryTurn turn, int remaining, CancellationToken token)
    {
        // Keep both the task and the next action when a long answer has to be clipped.
        if (turn.KeepEnding && remaining >= 128)
        {
            var text = turn.Message;
            var start = Utf16Text.SuffixStart(text, Math.Max(0, text.Length - Math.Min(768, remaining / 3)));
            var tail = Omission + text[start..];
            var cost = InputTokenEstimate.CountText(tail, remaining, token);
            if (cost <= remaining / 2)
                return InputTokenEstimate.Prefix(text[..start], remaining - cost - 4, token) + tail;
        }
        return InputTokenEstimate.Prefix(turn.Message, remaining, token);
    }
}
