using System.Text;

namespace Formlight.Agent.Core;

// Only a bounded projection crosses turns. Provider continuation items never enter this store.
internal static class ConversationContext
{
    // The caller has already checked the most recent turn's binding and any unverified effects.
    internal static string Build(IEnumerator<TurnRecord> newestFirst)
    {
        const int limit = 12 * 1024;
        var recent = new Stack<string>();
        var remaining = limit;
        do
        {
            var turn = newestFirst.Current;
            var result = turn.Result;
            var text = new StringBuilder()
                .Append("Turn ").Append(turn.Sequence).Append(' ').AppendLine(result.Status.ToString())
                .Append("User: ").AppendLine(Excerpt(turn.Prompt, 1024));
            if (turn.NeedsReview)
                text.AppendLine("Unverified effects. Do not replay. Inspect the current state.");
            if (result.StopReason is { } reason)
                text.Append("Stopped: ").AppendLine(reason.ToString());
            foreach (var instruction in turn.Instructions.Where(i => i.RequestNumber <= result.RequestNumber).TakeLast(8))
            {
                var label = instruction.RequestNumber <= result.Steps.Length ? "Correction: "
                    : result.Partial is { Text.Length: > 0 } ? "Correction in interrupted request (partial reply): "
                    : "Correction reserved for unfinished request (delivery unconfirmed): ";
                text.Append(label).AppendLine(Excerpt(instruction.Text, 512));
            }
            if (result.Status == TurnStatus.Completed)
                text.Append("Answer: ").AppendLine(Excerpt(result.Steps[^1].Text, 2048));
            if (result.Partial is { Text.Length: > 0 } partial)
                text.Append("Incomplete draft, verify before continuing: ").AppendLine(Excerpt(partial.Text, 2048));
            foreach (var (call, output) in result.Steps.SelectMany(s => s.Exchanges).TakeLast(6))
            {
                text.Append(call.Name).Append(' ').Append(output.Status).Append(' ');
                if (output.HistorySummary is { } summary)
                    text.AppendLine(Excerpt(summary, 720));
                else
                    text.Append(Excerpt(call.Arguments, 240)).Append(' ').AppendLine(Excerpt(output.CompactContent ?? output.Content, 480));
            }
            var part = Excerpt(text.ToString(), remaining);
            recent.Push(part);
            remaining -= part.Length;
        } while (remaining >= 256 && newestFirst.MoveNext());
        return string.Concat(recent);
    }

    private static string Excerpt(string value, int size)
    {
        if (value.Length <= size)
            return value;
        const string marker = " [truncated]\n";
        var count = size - marker.Length;
        if (char.IsHighSurrogate(value[count - 1]))
            count--;
        return value[..count] + marker;
    }
}
