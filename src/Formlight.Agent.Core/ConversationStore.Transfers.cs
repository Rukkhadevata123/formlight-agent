using System.Collections.Immutable;
using System.Text.Json.Serialization;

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

/// <summary>Which saved record inside a turn is quoted.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<QuoteKind>))]
public enum QuoteKind
{
    /// <summary>The turn's saved user prompt.</summary>
    Prompt,
    /// <summary>The turn's published final or inherited answer.</summary>
    Answer,
    /// <summary>One saved tool execution receipt.</summary>
    ToolResult
}

/// <summary>A user-selected interval in one saved prompt, answer or tool receipt. Offsets are UTF-16 after LF normalization.</summary>
public sealed record ConversationQuote(
    TurnLocation Source,
    QuoteKind Kind,
    int Start,
    string Text,
    string? CallId = null,
    string? ToolName = null,
    int? ReceiptIndex = null)
{
    /// <summary>Maximum size of one explicit selection.</summary>
    public const int Limit = 4096;

    /// <summary>One-based inclusive range for display.</summary>
    public string Label => Kind switch
    {
        QuoteKind.Prompt => $"{Source} · 问题 {Start + 1}–{Start + Text.Length}",
        QuoteKind.Answer => $"{Source} · 回答 {Start + 1}–{Start + Text.Length}",
        QuoteKind.ToolResult => $"{Source} · 工具 {ToolName ?? "tool"} ({CallId ?? "call"}) {Start + 1}–{Start + Text.Length}",
        _ => $"{Source} · {Start + 1}–{Start + Text.Length}"
    };

    /// <summary>Saved tool receipts eligible for explicit quoting on a settled, verified turn.</summary>
    public static ImmutableArray<SavedToolReceipt> QuotableReceipts(TurnRecord turn)
    {
        return turn.NeedsReview || IsUnsettledPlaceholder(turn)
            ? []
            : [.. ToolReceiptText.EnumerateReceipts(turn).Where(r => r.CanQuote)];
    }

    /// <summary>Return the LF-normalized saved text for one prompt, answer or tool receipt.</summary>
    public static string Body(TurnRecord turn, QuoteKind kind, string? callId = null, int? receiptIndex = null)
    {
        return ResolveBody(turn, kind, callId, receiptIndex).Body;
    }

    /// <summary>Validate selection offsets without silently cutting the quoted text or splitting UTF-16 pairs.</summary>
    public static ConversationQuote Select(TurnRecord turn, QuoteKind kind, int start = 0, int? end = null,
        string? callId = null, int? receiptIndex = null)
    {
        var (body, resolvedCallId, resolvedToolName, resolvedIndex) = ResolveBody(turn, kind, callId, receiptIndex);
        var stop = end ?? body.Length;
        var invalid = start < 0 || stop > body.Length || start >= stop || stop - start > Limit ||
            !Utf16Text.IsBoundary(body, start) || !Utf16Text.IsBoundary(body, stop) ||
            body.AsSpan(start, stop - start).IsWhiteSpace();
        return invalid ? throw new InvalidDataException($"请在原文中选取 1 至 {Limit} 个字符。")
            : new(turn.Location, kind, start, body[start..stop], resolvedCallId, resolvedToolName, resolvedIndex);
    }

    private static (string Body, string? CallId, string? ToolName, int? ReceiptIndex) ResolveBody(
        TurnRecord turn, QuoteKind kind, string? callId, int? receiptIndex)
    {
        if (!Enum.IsDefined(kind))
            throw new InvalidDataException("不支持的引用类型。");
        if (turn.NeedsReview)
            throw new InvalidDataException("请先核实待确认操作，再引用该轮内容。");
        if (IsUnsettledPlaceholder(turn))
            throw new InvalidDataException("只能引用已保存且结束的轮次内容。");

        if (kind is QuoteKind.Prompt or QuoteKind.Answer)
        {
            if (callId is not null || receiptIndex is not null)
                throw new InvalidDataException("问题或回答引用不能附带工具调用标识。");
            var text = kind == QuoteKind.Answer
                ? turn.Answer ?? throw new InvalidDataException("请选取已完成且没有待核实操作的轮次。")
                : turn.Answer is not null || turn.Result.Steps.Length > 0
                    ? turn.Prompt
                    : throw new InvalidDataException("请选取已完成且没有待核实操作的轮次。");
            return (ToolReceiptText.NormalizeNewlines(text), null, null, null);
        }

        if (string.IsNullOrWhiteSpace(callId))
            throw new InvalidDataException("引用工具回执时必须指定调用标识。");
        var receipts = ToolReceiptText.EnumerateReceipts(turn);
        SavedToolReceipt? match;
        if (receiptIndex is { } index)
        {
            if (index < 0 || index >= receipts.Length || receipts[index].CallId != callId)
                throw new InvalidDataException("找不到指定的工具回执，请重新选择。");
            match = receipts[index];
        }
        else
        {
            var matches = receipts.Where(r => r.CallId == callId && r.CanQuote).ToArray();
            if (matches.Length == 0)
                throw new InvalidDataException("找不到可引用的已保存工具回执。");
            if (matches.Length > 1)
                throw new InvalidDataException("该轮存在多个同名调用标识，请从界面重新选择具体回执。");
            match = matches[0];
        }
        return !match.CanQuote
            ? throw new InvalidDataException("只能引用已保存且有正文的工具回执。")
            : (match.Text, match.CallId, match.ToolName, match.Index);
    }

    private static bool IsUnsettledPlaceholder(TurnRecord turn)
    {
        return turn.Inherited is null &&
            turn.Result.Status == TurnStatus.Interrupted &&
            turn.Result.Error == "No final result recorded.";
    }
}

public sealed partial class ConversationStore
{
    /// <summary>Confirm that a preview still names the same saved text at admission. Allows same-conversation and tool quotes.</summary>
    public void VerifyQuote(ConversationQuote quote, Guid? destination)
    {
        _ = destination;
        var origin = quote.Source;
        if (quote.Text.Length is < 1 or > ConversationQuote.Limit)
            throw new InvalidDataException("引用选区长度无效，请重新选择。");

        TurnRecord turn;
        try { turn = At(origin.ConversationId, origin.Sequence); }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException("来源对话已删除或记录已变化，请移除失效引用后重新选择。", error);
        }

        if (turn.Location != origin)
            throw new InvalidDataException("来源轮次已变化，请重新选择引用。");

        var verified = ConversationQuote.Select(turn, quote.Kind, quote.Start,
            quote.Start + quote.Text.Length, quote.CallId, quote.ReceiptIndex);
        if (verified != quote)
            throw new InvalidDataException("引用内容与已保存原文不一致，请重新选择。");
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

        var metadata = ReadMetadata(through.ConversationId);
        var id = Guid.NewGuid();
        var temp = Path.Combine(_root, $".fork-{id:N}");
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(temp);
        else
            Directory.CreateDirectory(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var excluded = ImmutableDictionary.CreateBuilder<int, HistoryChoice>();
        var previews = new HashSet<Guid>();
        TurnRecord? last = null;
        try
        {
            for (var number = 1; number <= through.Sequence; number++)
            {
                var source = number == through.Sequence ? selected : At(through.ConversationId, number);
                if (metadata.Excluded(number) || metadata.StaleSummary(source))
                    excluded[number] = HistoryChoice.Exclude;
                var copy = Copy(source);
                Save(FileFor(temp, number), copy, replace: false);
                last = copy;
            }
            // Branches contain only prose, so a copied summary no longer has a checkpoint marker.
            if (excluded.Count > 0)
            {
                var selection = ConversationMetadata.Empty with { Version = 1, Selection = excluded.ToImmutable() };
                Save(Path.Combine(temp, MetadataFile), selection, replace: false);
            }
            Directory.Move(temp, PathFor(id));
            return last!;
        }
        catch
        {
            for (var number = last?.Sequence ?? 0; number > 0; number--)
                Discard(() => File.Delete(FileFor(temp, number)));
            Discard(() => File.Delete(Path.Combine(temp, MetadataFile)));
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
            var prompt = string.Join("\n\n", source.Instructions.Where(i => source.Result.StepFor(i.RequestNumber) is not null)
                .Select(i => i.Text).Prepend(source.Prompt));
            return new(id, Guid.NewGuid(), source.Sequence, DateTimeOffset.UtcNow, selected.Target, HistoryTurn.WithoutHandles(prompt, previews), false, null, [],
                new(source.Result.Status, 0, []), source.Model)
            {
                Inherited = new(source.Location, source.Answer is { } answer ? HistoryTurn.WithoutHandles(answer, previews) : null)
            };
        }
    }
}
