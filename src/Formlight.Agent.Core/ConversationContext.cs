using System.Collections.Immutable;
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

    /// <summary>The supplied history omitted parts of the selected exchanges or their receipts.</summary>
    public bool HistoryShortened { get; init; }

    /// <summary>Preserve gaps when a later request uses this checkpoint instead of the source turns.</summary>
    [JsonIgnore]
    public string HistoryWarning => FirstTurn > 1 ? $"Earlier turns before turn {FirstTurn} were omitted.\n" :
        HistoryShortened ? "The summarized history was shortened.\n" : "";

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

/// <summary>Bounded candidates, newest turn first. Only the adapter knows the remaining input budget.</summary>
public sealed record ConversationContext(int FirstTurn, int LastTurn, ImmutableArray<HistoryTurn> Turns, string RecentExchange)
{
    /// <summary>Selected historical prose, even outside the recent window.</summary>
    public ImmutableArray<(int Sequence, string Text)> Pins { get; private init; } = [];

    private FactSet State { get; init; } = FactSet.Initial;

    /// <summary>Bounded facts for the retained history.</summary>
    public string Facts => State.Text;

    /// <summary>Drop older details ahead of warnings and the newest correction when space is tight.</summary>
    public string FitFacts(int characters)
    {
        return State.Bound(characters).Text;
    }

    /// <summary>Fresh conversation.</summary>
    public static ConversationContext Empty { get; } = new(1, 0, [], "");

    /// <summary>A standalone request to resume the task. Never grants editing or confirms earlier effects.</summary>
    public static bool IsContinuation(string prompt)
    {
        var text = prompt.AsSpan().Trim();
        return text is "继续" || text.Equals("continue", StringComparison.OrdinalIgnoreCase);
    }

    internal static ConversationContext Build(IEnumerator<TurnRecord> newestFirst, HarnessPolicy policy,
        ConversationMetadata metadata, Func<int, TurnRecord> read)
    {
        // Bound admission even for many tiny messages or very large tool captures. Never hold past
        // TurnRecords (recordings, full logs, Git panels) for the lifetime of the new turn.
        const int turnLimit = 32;
        var remaining = 1024 * 1024;
        var last = newestFirst.Current.Sequence;
        var pins = ImmutableArray.CreateBuilder<(int, string)>();
        foreach (var (number, choice) in metadata.Selection.OrderBy(p => p.Key))
        {
            if (choice == HistoryChoice.Exclude)
                continue;
            var saved = read(number);
            var text = choice switch
            {
                HistoryChoice.PinQuestion => $"User: {saved.Prompt}",
                HistoryChoice.PinAnswer => $"Answer: {saved.Answer}",
                _ => $"User: {saved.Prompt}\nAnswer: {saved.Answer}"
            };
            var handles = saved.Result.Steps.SelectMany(s => s.Exchanges)
                .Select(x => x.Result.OutputId).OfType<Guid>().ToArray();
            pins.Add((number, HistoryTurn.WithoutHandles(text, handles)));
        }
        var exchange = "";
        int first;
        var facts = FactSet.Initial;
        var turns = ImmutableArray.CreateBuilder<HistoryTurn>();
        do
        {
            var turn = newestFirst.Current;
            if (metadata.Excluded(turn.Sequence))
            {
                first = turn.Sequence;
                turns.Add(new(turn.Sequence, $"Turn {turn.Sequence} excluded by user.\n", [], 0, false) { Excluded = true });
                if (turn.NeedsReview)
                    facts = facts with { Uncertain = true };
                continue;
            }
            var checkpoint = turn.Sequence <= metadata.IgnoreSummariesThrough ? null :
                turn.Result.Steps.LastOrDefault(s => s.Compaction is not null);
            var outputs = new Dictionary<Guid, ToolCall>();
            foreach (var (call, result) in turn.Result.Steps.SelectMany(step => step.Exchanges))
            {
                if (result.OutputId is { } id)
                    outputs[id] = call;
            }
            if (turn.Sequence == last && !metadata.StaleSummary(turn))
                exchange = HistoryTurn.WithoutHandles(LastExchange(turn, policy.RecentExchangeChars), outputs.Keys);
            turns.Add(HistoryTurn.From(turn, checkpoint, outputs, policy.RecentExchangeChars, ref remaining, metadata.Selection.GetValueOrDefault(turn.Sequence)));
            first = checkpoint?.Compaction?.FirstTurn ?? turn.Sequence;
            facts = facts.Prepend(DescribeFacts(turn, policy.FactChars, outputs.Keys, checkpoint?.Compaction), policy.FactChars);
            if (checkpoint is not null)
                break;
        } while (turns.Count < turnLimit && remaining >= 512 && newestFirst.MoveNext());

        return new(first, last, turns.ToImmutable(), exchange) { State = facts, Pins = pins.ToImmutable() };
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

    private static FactSet DescribeFacts(TurnRecord turn, int limit, ICollection<Guid> handles, ContextCheckpoint? prior)
    {
        var result = turn.Result;
        var facts = prior?.Split() ?? FactSet.Initial;
        var details = new StringBuilder(facts.Details);
        var correction = facts.Correction;
        foreach (var instruction in turn.Instructions)
        {
            if (instruction.RequestNumber > result.RequestNumber || ContextCheckpoint.Focus(instruction.Text) is not null)
                continue;
            var label = result.StepFor(instruction.RequestNumber) is not null ? "Correction: "
                : result.Partial is { Text.Length: > 0 } ? "Correction in interrupted request (partial reply): "
                : "Correction reserved for unfinished request (delivery unconfirmed): ";
            details.Append(correction);
            correction = label + instruction.Text + "\n";
        }
        foreach (var question in turn.Questions.Where(q => !q.Pending))
        {
            details.Append("User resolution ").Append(question.Id).Append(": ").Append(question.Text).Append(" -> ")
                .AppendLine(question.Cancelled ? "Cancelled" : question.Answer);
        }
        AppendReceipts(details, result.Steps.Skip(prior?.ThroughStep ?? 0));
        var outcome = new StringBuilder();
        if (result.StopReason is { } reason)
            outcome.Append("Stopped: ").AppendLine(reason.ToString());
        if (result.Evidence?.AnswerOnly is { } boundary)
            outcome.Append("Turn ").Append(turn.Sequence).Append(" tool cutoff: ").AppendLine(boundary.ToString());
        if (result.Evidence is { } e && (e.Checks > 0 || e.Commits > 0 || e.Previews > 0))
            outcome.Append("Turn ").Append(turn.Sequence).Append(" final: ").AppendLine(e.Summary());
        return new FactSet(HistoryTurn.WithoutHandles(details.ToString(), handles),
            outcome.Length > 0 ? outcome.ToString() : facts.Outcome,
            HistoryTurn.WithoutHandles(correction, handles), turn.NeedsReview || facts.Uncertain).Bound(limit);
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
        var start = Utf16Text.SuffixStart(text, text.Length - limit + omitted.Length);
        return omitted + text[start..];
    }

    // Reserve room before truncating, without interpreting labels in untrusted tool output.
    internal sealed record FactSet(string Details, string Outcome, string Correction, bool Uncertain)
    {
        internal static FactSet Initial { get; } = new("", "", "", false);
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
                var prefix = Utf16Text.PrefixEnd(correction, room / 2);
                correction = correction[..prefix] + Tail(correction[prefix..], room - prefix);
            }
            return new(Tail(Details, remaining - correction.Length), outcome, correction, Uncertain);
        }

        internal FactSet Prepend(FactSet older, int limit)
        {
            if (older == Initial)
                return this;
            if (this == Initial)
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
        var count = Utf16Text.PrefixEnd(value, size - marker.Length);
        return value[..count] + marker;
    }
}
