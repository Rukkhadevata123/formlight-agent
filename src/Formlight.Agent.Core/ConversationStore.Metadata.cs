using System.Text.Json;

namespace Formlight.Agent.Core;

/// <summary>User-managed display title and organization flags, stored separately from turn prompts.</summary>
public sealed record ConversationMetadata(
    string? Title,
    bool Pinned,
    DateTimeOffset? PinnedAt,
    bool Archived,
    DateTimeOffset? ArchivedAt,
    int Version)
{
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
        var validFlags = metadata.Version >= 1 &&
            metadata.Pinned == metadata.PinnedAt.HasValue &&
            metadata.Archived == metadata.ArchivedAt.HasValue;
        return validTitle && validFlags
            ? metadata : throw new InvalidDataException("对话元数据记录无效。");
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
