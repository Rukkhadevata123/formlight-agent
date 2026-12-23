using System.Text;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>The covered prior turns and prefix of the active turn. The original steps remain authoritative.</summary>
public sealed record ContextCheckpoint(int FirstTurn, int ThroughTurn, int ThroughStep, bool Manual,
    int? BeforeTokens, [property: JsonPropertyName("facts")] string Details, string RecentExchange)
{
    /// <summary>Most recent execution conclusion, independent of the model summary.</summary>
    public string Outcome { get; init; } = "";

    /// <summary>Latest correction including its delivery state.</summary>
    public string Correction { get; init; } = "";

    /// <summary>Unknown effects still require verification, never automatic replay.</summary>
    public bool Uncertain { get; init; }

    /// <summary>Combined text within the configured fact budget.</summary>
    [JsonIgnore]
    public string Facts => Split().Text;

    internal ConversationContext.FactSet Split()
    {
        return new(Details, Outcome, Correction, Uncertain);
    }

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
public sealed record ConversationContext(int FirstTurn, int LastTurn, string Earlier, string Recent, string RecentExchange)
{
    private FactSet State { get; init; } = FactSet.Empty;

    /// <summary>Bounded facts for the retained history.</summary>
    public string Facts => State.Text;

    /// <summary>Fresh conversation.</summary>
    public static ConversationContext Empty { get; } = new(1, 0, "", "", "");

    internal static ConversationContext Build(IEnumerator<TurnRecord> newestFirst, HarnessPolicy policy)
    {
        var latest = newestFirst.Current;
        var last = latest.Sequence;
        var recent = "";
        var first = last;
        var earlier = new Stack<string>();
        var facts = FactSet.Empty;
        var size = 0;
        do
        {
            var turn = newestFirst.Current;
            var steps = turn.Result.Steps;
            var checkpoint = steps.LastOrDefault(s => s.Compaction is not null);
            var state = DescribeFacts(turn, policy.FactChars);
            var text = Describe(turn, state.Text, checkpoint, policy.RecentExchangeChars);
            if (turn.Sequence == last)
                recent = text;
            else
                earlier.Push(text);
            first = checkpoint?.Compaction?.FirstTurn ?? turn.Sequence;
            size += text.Length;
            facts = facts.Prepend(state, policy.FactChars);
            if (checkpoint is not null)
                break;
        } while (size < 2 * 1024 * 1024 && newestFirst.MoveNext());
        return new(first, last, string.Concat(earlier), recent, LastExchange(latest, policy.RecentExchangeChars)) { State = facts };
    }

    private static string LastExchange(TurnRecord turn, int limit)
    {
        if (turn.Answer is not { } answer)
            return "";
        if (turn.Result.Steps.LastOrDefault()?.Compaction is { } checkpoint)
            return checkpoint.RecentExchange.Length <= limit ? checkpoint.RecentExchange : "";
        var text = $"Recent user: {turn.Prompt}\nAssistant: {answer}\n";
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
        if (turn.Answer is { } answer && result.Steps.LastOrDefault()?.Compaction is null)
            text.Append("Answer: ").AppendLine(Excerpt(answer, 4096));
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

    private static FactSet DescribeFacts(TurnRecord turn, int limit)
    {
        var result = turn.Result;
        var prior = result.Steps.LastOrDefault(s => s.Compaction is not null)?.Compaction;
        var facts = prior?.Split() ?? FactSet.Empty;
        var details = new StringBuilder(facts.Details);
        var correction = facts.Correction;
        foreach (var instruction in turn.Instructions)
        {
            if (instruction.RequestNumber > result.RequestNumber || ContextCheckpoint.Focus(instruction.Text) is not null)
                continue;
            var label = instruction.RequestNumber <= result.Steps.Length ? "Correction: "
                : result.Partial is { Text.Length: > 0 } ? "Correction in interrupted request (partial reply): "
                : "Correction reserved for unfinished request (delivery unconfirmed): ";
            details.Append(correction);
            correction = label + instruction.Text + "\n";
        }
        AppendReceipts(details, result.Steps.Skip(prior?.ThroughStep ?? 0));
        var outcome = new StringBuilder();
        if (result.StopReason is { } reason)
            outcome.Append("Stopped: ").AppendLine(reason.ToString());
        if (result.Evidence is { } e && (e.Checks > 0 || e.Commits > 0 || e.Previews > 0))
            outcome.Append("Turn ").Append(turn.Sequence).Append(" final: ").AppendLine(e.Summary());
        return new FactSet(details.ToString(), outcome.Length > 0 ? outcome.ToString() : facts.Outcome,
            correction, turn.NeedsReview || facts.Uncertain).Bound(limit);
    }

    /// <summary>Keep prior corrections and unresolved effects separate from free-form receipt text.</summary>
    public ContextCheckpoint Checkpoint(int through, bool manual, int? beforeTokens, IEnumerable<AgentStep> steps, int limit)
    {
        var details = new StringBuilder(State.Details);
        var uncertain = AppendReceipts(details, steps);
        var updated = State with { Details = details.ToString(), Uncertain = State.Uncertain || uncertain };
        var facts = updated.Bound(limit);
        return new(FirstTurn, LastTurn, through, manual, beforeTokens, facts.Details, RecentExchange)
        {
            Outcome = facts.Outcome,
            Correction = facts.Correction,
            Uncertain = facts.Uncertain
        };
    }

    private static bool AppendReceipts(StringBuilder text, IEnumerable<AgentStep> steps)
    {
        var uncertain = false;
        foreach (var (call, result) in steps.SelectMany(s => s.Exchanges))
        {
            if (result.Status == ToolStatus.Uncertain)
            {
                uncertain = true;
                text.Append("Uncertain ").Append(call.Name).AppendLine(". Check effects, never replay.");
            }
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
        return uncertain;
    }

    private static string Tail(string text, int limit)
    {
        if (text.Length <= limit)
            return text;
        const string omitted = "[older facts omitted]\n";
        if (limit <= omitted.Length)
            return "";
        var start = text.Length - limit + omitted.Length;
        if (char.IsLowSurrogate(text[start]))
            start++;
        return omitted + text[start..];
    }

    // Reserve room before truncating, without interpreting labels in untrusted tool output.
    internal sealed record FactSet(string Details, string Outcome, string Correction, bool Uncertain)
    {
        internal static FactSet Empty { get; } = new("", "", "", false);
        private const string Warning = "Uncertain effects. Do not replay. Inspect the current state.\n";
        internal string Text => Details + Outcome + (Uncertain ? Warning : "") + Correction;

        internal FactSet Bound(int limit)
        {
            var remaining = limit - (Uncertain ? Warning.Length : 0);
            var outcome = Tail(Outcome, Math.Min(192, remaining));
            remaining -= outcome.Length;
            // Preserve the delivery label, leading restrictions and the latest words of a long correction.
            var correction = Correction;
            var room = Math.Min(1024, remaining);
            if (room < 2)
            {
                correction = "";
            }
            else if (correction.Length > room)
            {
                var prefix = room / 2;
                if (char.IsHighSurrogate(correction[prefix - 1]))
                    prefix--;
                correction = correction[..prefix] + Tail(correction[prefix..], room - prefix);
            }
            return new(Tail(Details, remaining - correction.Length), outcome, correction, Uncertain);
        }

        internal FactSet Prepend(FactSet older, int limit)
        {
            if (older == Empty)
                return this;
            if (this == Empty)
                return older;
            var details = older.Details + (Outcome.Length > 0 ? older.Outcome : "") +
                (Correction.Length > 0 ? older.Correction : "") + Details;
            return new FactSet(details, Outcome.Length > 0 ? Outcome : older.Outcome,
                Correction.Length > 0 ? Correction : older.Correction, Uncertain || older.Uncertain).Bound(limit);
        }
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
