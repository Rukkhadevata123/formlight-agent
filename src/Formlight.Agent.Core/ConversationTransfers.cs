using System.Text.RegularExpressions;

namespace Formlight.Agent.Core;

/// <summary>A published position, including the expected identity of the selected turn.</summary>
public sealed record TurnLocation(Guid ConversationId, Guid TurnId, int Sequence)
{
    /// <summary>Short local label, never a session handle.</summary>
    public override string ToString()
    {
        return $"{ConversationId.ToString("N")[..8]} · 第 {Sequence} 轮";
    }
}

/// <summary>Text-only ancestry in a new conversation.</summary>
public sealed record InheritedTurn(TurnLocation Source, string? Answer);

/// <summary>A user-selected interval in one published question or answer. Offsets are UTF-16 after LF normalization.</summary>
public sealed record ConversationQuote(TurnLocation Source, bool Answer, int Start, string Text)
{
    /// <summary>Maximum size of one explicit selection.</summary>
    public const int Limit = 4096;

    /// <summary>One-based inclusive range for display.</summary>
    public string Label => $"{Source} · {(Answer ? "回答" : "问题")} {Start + 1}–{Start + Text.Length}";

    /// <summary>No corrections, tool outputs, private reasoning, queued messages or active drafts.</summary>
    public static string Body(TurnRecord turn, bool answer)
    {
        var text = turn.Answer is { } final && !turn.NeedsReview ? (answer ? final : turn.Prompt)
            : throw new InvalidDataException("请选取已完成且没有待核实操作的轮次。");
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>Validate browser selection offsets without silently cutting the quoted text.</summary>
    public static ConversationQuote Select(TurnRecord turn, bool answer, int start = 0, int? end = null)
    {
        var body = Body(turn, answer);
        var stop = end ?? body.Length;
        var invalid = start < 0 || stop > body.Length || start >= stop || stop - start > Limit ||
            char.IsLowSurrogate(body[start]) || stop < body.Length && char.IsLowSurrogate(body[stop]) ||
            body.AsSpan(start, stop - start).IsWhiteSpace();
        return invalid ? throw new InvalidDataException($"请在原文中选取 1 至 {Limit} 个字符。")
            : new(turn.Location, answer, start, body[start..stop]);
    }
}

public sealed partial class ConversationStore
{
    /// <summary>Confirm that a preview still names the same published text at admission.</summary>
    public void VerifyQuote(ConversationQuote quote, Guid? destination)
    {
        var origin = quote.Source;
        if (origin.ConversationId == destination || quote.Text.Length > ConversationQuote.Limit ||
            ConversationQuote.Select(At(origin.ConversationId, origin.Sequence), quote.Answer, quote.Start,
                quote.Start + quote.Text.Length) != quote)
        {
            throw new InvalidDataException("请重新选择另一段对话的原文。");
        }
    }

    /// <summary>Publish a self-contained text branch in one rename. Never open a workspace or replay a dispatch.</summary>
    public TurnRecord Fork(TurnLocation through)
    {
        var original = PathFor(through.ConversationId);
        RejectLink(_root);
        RejectLink(original);
        using var lease = Reserve(original);
        var latest = Recent(through.ConversationId).FirstOrDefault();
        var selected = At(through.ConversationId, through.Sequence);
        if (latest is null || latest.NeedsReview || selected.Location != through || selected.Answer is null || selected.NeedsReview)
            throw new InvalidDataException("请先核实原对话的操作，再从已完成的轮次创建分支。");

        var id = Guid.NewGuid();
        var temp = Path.Combine(_root, $".fork-{id:N}");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(temp);
        else
            Directory.CreateDirectory(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var previews = new HashSet<Guid>();
        TurnRecord? last = null;
        try
        {
            for (var number = 1; number <= through.Sequence; number++)
            {
                var source = number == through.Sequence ? selected : At(through.ConversationId, number);
                var copy = Copy(source);
                Save(FileFor(temp, number), copy, replace: false);
                last = copy;
            }
            Directory.Move(temp, PathFor(id));
            return last!;
        }
        catch
        {
            for (var number = last?.Sequence ?? 0; number > 0; number--)
                Discard(() => File.Delete(FileFor(temp, number)));
            Discard(() => Directory.Delete(temp));
            throw;
        }

        TurnRecord Copy(TurnRecord source)
        {
            if (source.Target != selected.Target)
                throw new InvalidDataException("原对话的工作区绑定不一致。");
            foreach (var exchange in source.Result.Steps.SelectMany(step => step.Exchanges))
            {
                if (exchange is { Call.Name: "apply_patch", Result.OutputId: { } key })
                    previews.Add(key);
            }

            // Delivered corrections survive as prose. Pending corrections and follow-ups carry no authority.
            var prompt = string.Join("\n\n", source.Instructions.Where(i => i.RequestNumber <= source.Result.Steps.Length)
                .Select(i => i.Text).Prepend(source.Prompt));
            return new(id, Guid.NewGuid(), source.Sequence, DateTimeOffset.UtcNow, selected.Target, WithoutPreviews(prompt), false, null, [],
                new(source.Result.Status, 0, []), source.Model)
            {
                Inherited = new(source.Location, source.Answer is { } answer ? WithoutPreviews(answer) : null)
            };
        }

        string WithoutPreviews(string text)
        {
            // A model may have quoted a real preview ID in prose. Keep unrelated identifiers intact.
            return previews.Count == 0 ? text : Identifier().Replace(text, match =>
                Guid.TryParse(match.ValueSpan, out var key) && previews.Contains(key) ? "[preview omitted]" : match.Value);
        }
    }

    [GeneratedRegex(@"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}|[0-9a-fA-F]{32}")]
    private static partial Regex Identifier();
}
