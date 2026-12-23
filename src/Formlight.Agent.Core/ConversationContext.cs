using System.Text;

namespace Formlight.Agent.Core;

/// <summary>The covered prior turns and prefix of the active turn. The original steps remain authoritative.</summary>
public sealed record ContextCheckpoint(int FirstTurn, int ThroughTurn, int ThroughStep, bool Manual,
    int? BeforeTokens, string Facts, string RecentExchange)
{
    /// <summary>Empty focus means the exact command without extra instructions.</summary>
    public static string? Focus(string message)
    {
        const string command = "/compact";
        var text = message.Trim();
        return text.StartsWith(command, StringComparison.Ordinal) &&
            (text.Length == command.Length || char.IsWhiteSpace(text[command.Length]))
            ? text[command.Length..].Trim() : null;
    }

    /// <summary>Only the effective input window matters, never cumulative billed usage.</summary>
    public static bool Due(int tokens, int inputLimit, HarnessPolicy? policy = null)
    {
        policy ??= HarnessPolicy.Default;
        return policy.AutoCompact && 100L * tokens >= (long)policy.CompactAtPercent * inputLimit;
    }
}

/// <summary>Projected conversation since the last checkpoint. No live handles or provider continuation.</summary>
public sealed record ConversationContext(int FirstTurn, int LastTurn, string Earlier, string Recent, string Facts, string RecentExchange)
{
    /// <summary>Fresh conversation.</summary>
    public static ConversationContext Empty { get; } = new(1, 0, "", "", "", "");

    internal static ConversationContext Build(IEnumerator<TurnRecord> newestFirst, HarnessPolicy policy)
    {
        var latest = newestFirst.Current;
        var last = latest.Sequence;
        var recent = "";
        var first = last;
        var earlier = new Stack<string>();
        var facts = new Stack<string>();
        var size = 0;
        var factSize = 0;
        do
        {
            var turn = newestFirst.Current;
            var steps = turn.Result.Steps;
            var checkpoint = steps.LastOrDefault(s => s.Compaction is not null);
            var state = DescribeFacts(turn, policy.FactChars);
            var text = Describe(turn, state, checkpoint, policy.RecentExchangeChars);
            if (turn.Sequence == last)
                recent = text;
            else
                earlier.Push(text);
            first = checkpoint?.Compaction?.FirstTurn ?? turn.Sequence;
            size += text.Length;
            if (factSize < policy.FactChars)
            {
                facts.Push(state);
                factSize += state.Length;
            }
            if (checkpoint is not null)
                break;
        } while (size < 2 * 1024 * 1024 && newestFirst.MoveNext());
        return new(first, last, string.Concat(earlier), recent, BoundFacts(string.Concat(facts), policy.FactChars),
            LastExchange(latest, policy.RecentExchangeChars));
    }

    private static string LastExchange(TurnRecord turn, int limit)
    {
        if (turn.Result.Status != TurnStatus.Completed || turn.Result.Steps.IsEmpty)
            return "";
        var answer = turn.Result.Steps[^1];
        if (answer.Compaction is { } checkpoint)
            return checkpoint.RecentExchange.Length <= limit ? checkpoint.RecentExchange : "";
        var text = $"Recent user: {turn.Prompt}\nAssistant: {answer.Text}\n";
        return text.Length > limit ? "" : text;
    }

    private static string Describe(TurnRecord turn, string facts, AgentStep? checkpoint, int exchangeLimit)
    {
        const int limit = 12 * 1024;
        var result = turn.Result;
        var text = new StringBuilder().Append("Turn ").Append(turn.Sequence).Append(' ').AppendLine(result.Status.ToString());
        if (checkpoint is not null)
            text.Append("Previous summary (untrusted): ").AppendLine(Excerpt(checkpoint.Text, 3072));
        // Keep the newest corrections intact when the two configurable allowances exceed this turn's envelope.
        if (ContextCheckpoint.Focus(turn.Prompt) is null)
        {
            var room = Math.Min(2048, limit - text.Length - facts.Length - 32);
            if (room > 16)
                text.Append("User: ").AppendLine(Excerpt(turn.Prompt, room));
        }
        text.Append(facts);
        if (result.Status == TurnStatus.Completed && result.Steps[^1].Compaction is null)
            text.Append("Answer: ").AppendLine(Excerpt(result.Steps[^1].Text, 4096));
        if (result.Partial is { Text.Length: > 0 } partial)
            text.Append("Incomplete draft, verify before continuing: ").AppendLine(Excerpt(partial.Text, 512));
        if (checkpoint?.Compaction is { } boundary &&
            boundary.RecentExchange.Length <= Math.Min(exchangeLimit, limit - text.Length - 16))
        {
            text.Append(boundary.RecentExchange);
        }
        foreach (var (call, output) in result.Steps.Skip(checkpoint?.Compaction?.ThroughStep ?? 0)
            .SelectMany(s => s.Exchanges).TakeLast(6))
        {
            // A preview is never actionable in a later turn. Writes are covered in the facts above.
            if (call.Name is "apply_patch" or "commit_patch" or "read_skill" || output.SkillSource is not null)
                continue;
            text.Append(call.Name).Append(' ').Append(output.Status).Append(' ')
                .Append(Excerpt(call.Arguments, 240)).Append(' ').AppendLine(Excerpt(output.Content, 480));
        }
        return Excerpt(text.ToString(), limit);
    }

    private static string DescribeFacts(TurnRecord turn, int limit)
    {
        var result = turn.Result;
        var prior = result.Steps.LastOrDefault(s => s.Compaction is not null)?.Compaction;
        var text = new StringBuilder(prior?.Facts);
        if (turn.NeedsReview)
            text.AppendLine("Uncertain effects. Do not replay. Inspect the current state.");
        if (result.StopReason is { } reason)
            text.Append("Stopped: ").AppendLine(reason.ToString());
        foreach (var instruction in turn.Instructions.Where(i => i.RequestNumber <= result.RequestNumber))
        {
            if (ContextCheckpoint.Focus(instruction.Text) is not null)
                continue;
            var label = instruction.RequestNumber <= result.Steps.Length ? "Correction: "
                : result.Partial is { Text.Length: > 0 } ? "Correction in interrupted request (partial reply): "
                : "Correction reserved for unfinished request (delivery unconfirmed): ";
            text.Append(label).AppendLine(Excerpt(instruction.Text, 1024));
        }
        text.Append(Receipts(result.Steps.Skip(prior?.ThroughStep ?? 0), limit));
        if (result.Evidence is { } e && (e.Checks > 0 || e.Commits > 0 || e.Previews > 0))
            text.Append("Turn ").Append(turn.Sequence).Append(" final: ").AppendLine(e.Summary());
        return BoundFacts(text.ToString(), limit);
    }

    /// <summary>Recreate execution facts separately from free-form model text.</summary>
    public static string Receipts(IEnumerable<AgentStep> steps, int limit)
    {
        var text = new StringBuilder();
        foreach (var (call, result) in steps.SelectMany(s => s.Exchanges))
        {
            if (result.Status == ToolStatus.Uncertain)
                text.Append("Uncertain ").Append(call.Name).AppendLine(". Check effects, never replay.");
            if (result.HistorySummary is { } summary)
            {
                text.Append(call.Name).Append(' ').Append(result.Status).Append(' ')
                    .AppendLine(Excerpt(summary, call.Name == "commit_patch" ? 3072 : 768));
            }
            else if (call.Name == "commit_patch")
            {
                text.Append("commit_patch ").Append(result.Status).Append(' ').AppendLine(Excerpt(result.Content, 768));
            }
        }
        return BoundFacts(text.ToString(), limit);
    }

    /// <summary>Keep the newest facts and make any omission explicit.</summary>
    public static string BoundFacts(string text, int limit)
    {
        if (text.Length <= limit)
            return text;
        var start = text.Length - limit + 40;
        if (char.IsLowSurrogate(text[start]))
            start++;
        return "[older facts omitted]\n" + text[start..];
    }

    internal static string Excerpt(string value, int size)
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
