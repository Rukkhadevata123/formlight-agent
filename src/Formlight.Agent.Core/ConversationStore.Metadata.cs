using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Automatic selection for one saved exchange.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistoryChoice>))]
public enum HistoryChoice
{
    /// <summary>Use normal window selection.</summary>
    Auto,
    /// <summary>Include the prompt.</summary>
    PinQuestion,
    /// <summary>Include the final answer.</summary>
    PinAnswer,
    /// <summary>Include the question and answer.</summary>
    PinBoth,
    /// <summary>Omit this turn from automatic inputs.</summary>
    Exclude
}

/// <summary>User-managed display title and organization flags, stored separately from turn prompts.</summary>
public sealed record ConversationMetadata(
    string? Title,
    bool Pinned,
    DateTimeOffset? PinnedAt,
    bool Archived,
    DateTimeOffset? ArchivedAt,
    int Version)
{
    /// <summary>Non-default choices by turn number.</summary>
    public ImmutableDictionary<int, HistoryChoice> Selection { get; init; } = [];
    /// <summary>Skip checkpoints through this turn after changing exclusions.</summary>
    public int IgnoreSummariesThrough { get; init; }
    /// <summary>Test whether a saved exchange is hidden from the model.</summary>
    public bool Excluded(int sequence)
    {
        return Selection.GetValueOrDefault(sequence) == HistoryChoice.Exclude;
    }

    internal bool StaleSummary(TurnRecord turn)
    {
        return turn.Sequence <= IgnoreSummariesThrough && turn.Result.Steps.LastOrDefault()?.Compaction is not null;
    }

    /// <summary>Maximum UTF-16 length for a custom display title.</summary>
    public const int TitleLimit = 120;

    /// <summary>Default metadata when a conversation has no sidecar file.</summary>
    public static ConversationMetadata Empty { get; } = new(null, false, null, false, null, 0);
}

public sealed partial class ConversationStore
{
    // A non-.json sidecar keeps turn numbering in Recent() completely unaffected by organization changes.
    private const string MetadataFile = "thread-meta";

    /// <summary>Derive the default prompt-based title without mutating or conflating a custom display name.</summary>
    public string DerivePromptTitle(TurnRecord latest, string? previousPromptTitle = null)
    {
        var prompt = latest.Prompt.Trim();
        if (ContextCheckpoint.Focus(prompt) is not null || ConversationContext.IsContinuation(prompt))
        {
            prompt = previousPromptTitle ?? Recent(latest.ConversationId).Skip(1)
                .FirstOrDefault(r => ContextCheckpoint.Focus(r.Prompt) is null &&
                    !ConversationContext.IsContinuation(r.Prompt))?.Prompt.Trim() ?? prompt;
        }
        var title = Utf16Text.Shorten(prompt, 80);
        return latest.Inherited is not null ? $"分支 · {title}" : title;
    }

    /// <summary>Read mutable conversation metadata, returning Empty when no sidecar file exists.</summary>
    public ConversationMetadata ReadMetadata(Guid id)
    {
        var directory = PathFor(id);
        RejectLink(_root);
        RejectLink(directory);
        if (!Directory.Exists(directory))
            throw new InvalidDataException("Unknown conversation.");

        var file = Path.Combine(directory, MetadataFile);
        ConversationMetadata metadata;
        try { metadata = Load<ConversationMetadata>(file); }
        catch (FileNotFoundException) { return ConversationMetadata.Empty; }
        catch (JsonException e) { throw new InvalidDataException("无法解析对话元数据，已保留原文件。", e); }

        var validTitle = metadata.Title is null || IsValidTitle(metadata.Title);
        var validFlags = metadata.Version >= 1 && metadata.IgnoreSummariesThrough >= 0 &&
            metadata.Selection is not null && metadata.Selection.All(p => p.Key > 0 && Enum.IsDefined(p.Value)) &&
            metadata.Pinned == metadata.PinnedAt.HasValue &&
            metadata.Archived == metadata.ArchivedAt.HasValue;
        return validTitle && validFlags
            ? metadata : throw new InvalidDataException("对话元数据记录无效。");
    }

    /// <summary>Change automatic inclusion without rewriting evidence or old summaries.</summary>
    public ConversationMetadata SelectHistory(TurnLocation source, int version, HistoryChoice choice)
    {
        return UpdateMetadata(source.ConversationId, version, current =>
        {
            var turn = At(source.ConversationId, source.Sequence);
            if (turn.Location != source || !Enum.IsDefined(choice))
                throw new InvalidDataException("轮次已变化，请刷新。");
            if (choice is HistoryChoice.PinQuestion or HistoryChoice.PinAnswer or HistoryChoice.PinBoth &&
                (turn.Answer is null || turn.NeedsReview || ContextCheckpoint.Focus(turn.Prompt) is not null))
            {
                throw new InvalidDataException("只能固定已完成且已核实的问答。");
            }

            var choices = choice == HistoryChoice.Auto
                ? current.Selection.Remove(source.Sequence) : current.Selection.SetItem(source.Sequence, choice);
            return choices.Values.Count(v => v != HistoryChoice.Exclude) > 8
                ? throw new InvalidDataException("每个对话最多固定 8 轮。") : current with
                {
                    Selection = choices,
                    IgnoreSummariesThrough = current.Excluded(source.Sequence) != (choice == HistoryChoice.Exclude)
                    ? Recent(source.ConversationId).First().Sequence : current.IgnoreSummariesThrough
                };
        });
    }

    /// <summary>Filter the bounded history used for temporary questions.</summary>
    public IEnumerable<TurnRecord> AsideHistory(Guid id, IEnumerable<TurnRecord> recent)
    {
        var metadata = ReadMetadata(id);
        return recent.Where(t => !metadata.Excluded(t.Sequence) && !metadata.StaleSummary(t));
    }

    /// <summary>Set or clear the display title under optimistic concurrency and the conversation lease.</summary>
    public ConversationMetadata Rename(Guid id, int expectedVersion, string? title)
    {
        string? normalized = null;
        if (title is not null)
        {
            normalized = title.Trim();
            if (!IsValidTitle(normalized))
                throw new InvalidDataException($"对话标题需为 1 至 {ConversationMetadata.TitleLimit} 个字符，不能包含换行或控制字符。");
        }
        return UpdateMetadata(id, expectedVersion, current => current with { Title = normalized });
    }

    /// <summary>Pin or unpin a conversation without touching turn files or sequence numbers.</summary>
    public ConversationMetadata SetPinned(Guid id, int expectedVersion, bool pinned)
    {
        return UpdateMetadata(id, expectedVersion, current => current with
        {
            Pinned = pinned,
            PinnedAt = pinned ? (current.Pinned ? current.PinnedAt ?? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow) : null
        });
    }

    /// <summary>Archive or restore a conversation without touching turn files or sequence numbers.</summary>
    public ConversationMetadata SetArchived(Guid id, int expectedVersion, bool archived)
    {
        return UpdateMetadata(id, expectedVersion, current => current with
        {
            Archived = archived,
            ArchivedAt = archived ? (current.Archived ? current.ArchivedAt ?? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow) : null
        });
    }

    private ConversationMetadata UpdateMetadata(Guid id, int expectedVersion, Func<ConversationMetadata, ConversationMetadata> transform)
    {
        var path = PathFor(id);
        RejectLink(_root);
        RejectLink(path);
        if (!Directory.Exists(path))
            throw new InvalidDataException("Unknown conversation.");

        using var lease = Reserve(path);
        if (Recent(id).FirstOrDefault() is null)
            throw new InvalidDataException("Missing conversation.");

        var current = ReadMetadata(id);
        if (current.Version != expectedVersion)
            throw new InvalidDataException("对话名称或状态已在其他标签页更新，请核对后重试。");

        var next = transform(current) with { Version = current.Version + 1 };
        var file = Path.Combine(path, MetadataFile);
        Save(file, next, File.Exists(file));
        return next;
    }

    private static bool IsValidTitle(string title)
    {
        if (title.Length is < 1 or > ConversationMetadata.TitleLimit || string.IsNullOrWhiteSpace(title) ||
            title != title.Trim() || !ToolReceiptText.IsWellFormedUtf16(title))
        {
            return false;
        }
        foreach (var ch in title)
        {
            if (char.IsControl(ch))
                return false;
        }
        return true;
    }
}
