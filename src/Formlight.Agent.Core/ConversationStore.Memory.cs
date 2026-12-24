using System.Text.Json;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>The user chooses a scope for each individual fact.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MemoryScope>))]
public enum MemoryScope
{
    /// <summary>Only the original conversation.</summary>
    Conversation,
    /// <summary>Other conversations on the same host and verified local directory.</summary>
    Workspace
}

/// <summary>An explicit note tied to a completed turn in its source conversation.</summary>
public sealed record SavedMemory(Guid Id, TurnLocation Source, MemoryScope Scope, string Text, DateTimeOffset SavedAt,
    string Host, string? DirectoryId)
{
    /// <summary>Source and scope only, suitable for request diagnostics.</summary>
    [JsonIgnore]
    public string Label => $"{(Scope == MemoryScope.Conversation ? "对话" : "工作区")} · {Source} · {Id.ToString("N")[..8]}";
}

public sealed partial class ConversationStore
{
    // A sidecar belongs to the source conversation and follows its atomic removal. Only turn files use *.json.
    private const string NotesFile = "manual-notes";

    private SavedMemory[] ReadNotes(Guid id)
    {
        var directory = PathFor(id);
        var file = Path.Combine(directory, NotesFile);
        RejectLink(directory);
        SavedMemory[] notes;
        try { notes = Load<SavedMemory[]>(file); }
        catch (FileNotFoundException) { return []; }
        catch (JsonException e) { throw new InvalidDataException("无法解析手动记忆，已保留原文件。", e); }
        return notes.Length <= 32 && notes.All(n => n is not null && n.Source is { Sequence: > 0 } &&
            n.Source.ConversationId == id && n.Source.TurnId != Guid.Empty && n.Id != Guid.Empty &&
            Enum.IsDefined(n.Scope) && n.Text.Length is > 0 and <= 512 && !string.IsNullOrWhiteSpace(n.Text) &&
            !n.Text.Contains('\0') && (n.Scope != MemoryScope.Workspace || !string.IsNullOrEmpty(n.DirectoryId))) &&
            notes.DistinctBy(n => n.Id).Count() == notes.Length
            ? notes : throw new InvalidDataException("手动记忆记录无效。");
    }

    /// <summary>Capture all notes owned by this conversation for a subsequent deletion confirmation.</summary>
    public SavedMemory[] NotesForDeletion(Guid id)
    {
        RejectLink(_root);
        return ReadNotes(id);
    }

    /// <summary>Store only the text explicitly entered by the user. Never called by a model tool.</summary>
    public SavedMemory Remember(TurnLocation source, MemoryScope scope, string text)
    {
        text = text.Trim();
        if (!Enum.IsDefined(scope) || text.Length is 0 or > 512 || text.Contains('\0'))
            throw new InvalidDataException("请填写 1 至 512 个字符并选择记忆范围。");
        var path = PathFor(source.ConversationId);
        RejectLink(_root);
        RejectLink(path);
        using var lease = Reserve(path);
        var turn = At(source.ConversationId, source.Sequence);
        if (turn.Location != source || turn.Answer is null || turn.NeedsReview)
            throw new InvalidDataException("请从已完成的轮次保存记忆。");
        if (scope == MemoryScope.Workspace && string.IsNullOrEmpty(turn.Target.DirectoryId))
            throw new InvalidDataException("此工作区没有可核对的本机目录身份。");
        var file = Path.Combine(path, NotesFile);
        var notes = ReadNotes(source.ConversationId);
        if (notes.Length >= 32)
            throw new InvalidDataException("该对话已保存 32 条记忆，请先移除不再需要的条目。");
        if (notes.Any(n => n.Text == text && n.Scope == scope))
            throw new InvalidDataException("这个范围已经保存过同一条记忆。");
        var item = new SavedMemory(Guid.NewGuid(), source, scope, text, DateTimeOffset.UtcNow,
            turn.Target.Host, turn.Target.DirectoryId);
        Save(file, notes.Append(item).ToArray(), File.Exists(file));
        return item;
    }

    /// <summary>Remove an explicitly selected note without editing the turn or its diagnostics.</summary>
    public void Forget(Guid source, Guid memory)
    {
        var path = PathFor(source);
        RejectLink(_root);
        RejectLink(path);
        using var lease = Reserve(path);
        var notes = ReadNotes(source);
        if (!notes.Any(n => n.Id == memory))
            throw new InvalidDataException("这条记忆已不存在。");
        Save(Path.Combine(path, NotesFile), notes.Where(n => n.Id != memory).ToArray(), replace: true);
    }

    /// <summary>Read only matching notes. Project names and repository URLs never establish identity.</summary>
    public SavedMemory[] Memories(Guid? conversation, WorkspaceBinding target, Action? skipped = null)
    {
        RejectLink(_root);
        if (!Directory.Exists(_root))
            return [];
        List<SavedMemory> relevant = [];
        foreach (var path in Directory.EnumerateDirectories(_root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var id))
                continue;
            try
            {
                lock (_publication)
                {
                    if (!Path.Exists(Path.Combine(path, NotesFile)))
                        continue;
                }
                var matches = ReadNotes(id).Where(n => n.Host == target.Host && n.DirectoryId == target.DirectoryId &&
                    (n.Scope == MemoryScope.Conversation ? id == conversation : !string.IsNullOrEmpty(target.DirectoryId))).ToArray();
                foreach (var source in matches.DistinctBy(n => n.Source))
                {
                    var turn = At(id, source.Source.Sequence);
                    if (turn.Location != source.Source || turn.Answer is null || turn.NeedsReview ||
                        turn.Target.Host != target.Host || turn.Target.DirectoryId != target.DirectoryId)
                    {
                        throw new InvalidDataException("记忆与来源轮次不一致。");
                    }
                }
                var metadata = ReadMetadata(id);
                relevant.AddRange(matches.Where(m => !metadata.Excluded(m.Source.Sequence)));
            }
            catch (DirectoryNotFoundException) { } // A concurrent deletion withdrew this source.
            catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                skipped?.Invoke();
            }
        }
        return [.. relevant.OrderByDescending(n => n.SavedAt)];
    }
}
