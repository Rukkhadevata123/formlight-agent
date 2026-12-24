using System.Collections.Immutable;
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

/// <summary>Distinguish durable preferences from workspace facts that depend on file or branch state.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MemoryKind>))]
public enum MemoryKind
{
    /// <summary>Repository structure, build findings or decisions that must be re-verified when files or branches change.</summary>
    Fact,
    /// <summary>Durable collaboration, tooling or style preferences unaffected by ordinary file edits.</summary>
    Preference
}

/// <summary>Content fingerprint of one workspace-relative file captured when a fact was verified.</summary>
public sealed record MemoryFileStamp(string Path, string Hash);

/// <summary>Explicit user edits applied to an existing saved memory under the source conversation lease.</summary>
public sealed record MemoryUpdate(
    string? Text = null,
    MemoryScope? Scope = null,
    MemoryKind? Kind = null,
    bool? Enabled = null,
    ImmutableArray<string>? Paths = null,
    ImmutableArray<MemoryFileStamp>? FileStamps = null,
    string? Branch = null,
    string? Commit = null,
    bool RefreshVerification = false);

/// <summary>An explicit note tied to a completed turn in its source conversation.</summary>
public sealed record SavedMemory(Guid Id, TurnLocation Source, MemoryScope Scope, string Text, DateTimeOffset SavedAt,
    string Host, string? DirectoryId)
{
    /// <summary>Maximum number of workspace-relative paths linked to one saved memory.</summary>
    public const int MaxPaths = 8;

    /// <summary>Distinguish durable preferences from version-dependent workspace facts.</summary>
    public MemoryKind Kind { get; init; } = MemoryKind.Fact;

    /// <summary>Disabled memories remain inspectable in management UI without entering model requests.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Normalized workspace-relative paths associated with this memory.</summary>
    public ImmutableArray<string> Paths { get; init; } = [];

    /// <summary>File hashes recorded when a fact was saved or last re-verified.</summary>
    public ImmutableArray<MemoryFileStamp> FileStamps { get; init; } = [];

    /// <summary>Git branch observed when saved or last re-verified, if any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Branch { get; init; }

    /// <summary>Git commit observed when saved or last re-verified, if any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Commit { get; init; }

    /// <summary>Timestamp when the memory was last confirmed or re-verified.</summary>
    public DateTimeOffset VerifiedAt { get; init; } = SavedAt;

    /// <summary>Source, scope and kind summary suitable for request diagnostics.</summary>
    [JsonIgnore]
    public string Label => $"{(Scope == MemoryScope.Conversation ? "对话" : "工作区")} · {(Kind == MemoryKind.Preference ? "偏好" : "事实")} · {Source} · {Id.ToString("N")[..8]}";

    /// <inheritdoc/>
    public bool Equals(SavedMemory? other)
    {
        return other is not null &&
            Id == other.Id &&
            Source == other.Source &&
            Scope == other.Scope &&
            Text == other.Text &&
            SavedAt == other.SavedAt &&
            Host == other.Host &&
            DirectoryId == other.DirectoryId &&
            Kind == other.Kind &&
            Enabled == other.Enabled &&
            Branch == other.Branch &&
            Commit == other.Commit &&
            VerifiedAt == other.VerifiedAt &&
            Paths.SequenceEqual(other.Paths, StringComparer.Ordinal) &&
            FileStamps.SequenceEqual(other.FileStamps);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(Source);
        hash.Add(Scope);
        hash.Add(Text, StringComparer.Ordinal);
        hash.Add(SavedAt);
        hash.Add(Host, StringComparer.Ordinal);
        hash.Add(DirectoryId, StringComparer.Ordinal);
        hash.Add(Kind);
        hash.Add(Enabled);
        hash.Add(Branch, StringComparer.Ordinal);
        hash.Add(Commit, StringComparer.Ordinal);
        hash.Add(VerifiedAt);
        foreach (var path in Paths)
            hash.Add(path, StringComparer.Ordinal);
        foreach (var stamp in FileStamps)
            hash.Add(stamp);
        return hash.ToHashCode();
    }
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
        return notes.Length <= 32 && notes.All(n => IsValidMemory(id, n)) &&
            notes.DistinctBy(n => n.Id).Count() == notes.Length
            ? notes : throw new InvalidDataException("手动记忆记录无效。");
    }

    private static bool IsValidMemory(Guid conversationId, SavedMemory? note)
    {
        if (note is null || note.Source is not { Sequence: > 0 } ||
            note.Source.ConversationId != conversationId || note.Source.TurnId == Guid.Empty ||
            note.Id == Guid.Empty || !Enum.IsDefined(note.Scope) || !Enum.IsDefined(note.Kind) ||
            note.Text.Length is 0 or > 512 || string.IsNullOrWhiteSpace(note.Text) || note.Text.Contains('\0') ||
            note.Scope == MemoryScope.Workspace && string.IsNullOrEmpty(note.DirectoryId) ||
            note.VerifiedAt == default ||
            note.Branch is { Length: > 260 } || note.Branch?.Contains('\0') == true ||
            note.Commit is { Length: > 128 } || note.Commit?.Contains('\0') == true)
        {
            return false;
        }

        if (note.Paths.IsDefault || note.Paths.Length > SavedMemory.MaxPaths ||
            note.FileStamps.IsDefault || note.FileStamps.Length > SavedMemory.MaxPaths)
        {
            return false;
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in note.Paths)
        {
            if (!IsValidMemoryPath(path) || !seenPaths.Add(path))
                return false;
        }

        var seenStamps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stamp in note.FileStamps)
        {
            if (stamp is null || !seenPaths.Contains(stamp.Path) || !seenStamps.Add(stamp.Path) || !IsValidSha256(stamp.Hash))
                return false;
        }

        return true;
    }

    /// <summary>Normalize and validate optional workspace-relative paths attached to a memory.</summary>
    public static ImmutableArray<string> NormalizeMemoryPaths(IEnumerable<string>? paths)
    {
        if (paths is null)
            return [];
        var list = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in paths)
        {
            var normalized = raw?.Trim().Replace('\\', '/') ?? "";
            if (normalized.Length == 0)
                continue;
            if (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];
            if (!IsValidMemoryPath(normalized))
                throw new InvalidDataException($"关联文件路径无效：{raw}");
            if (!seen.Add(normalized))
                continue;
            if (list.Count >= SavedMemory.MaxPaths)
                throw new InvalidDataException($"每条记忆最多关联 {SavedMemory.MaxPaths} 个文件。");
            list.Add(normalized);
        }
        return list.ToImmutable();
    }

    /// <summary>Check whether a workspace-relative path is valid for linking to a memory.</summary>
    public static bool IsValidMemoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 260 ||
            path.StartsWith('/') || path.EndsWith('/') || path.Contains('\\') ||
            path.Any(char.IsControl) || path.Contains('\uFFFD'))
        {
            return false;
        }
        if (path.Length >= 2 && path[1] == ':')
            return false;
        foreach (var segment in path.Split('/'))
        {
            if (segment is "" or "." or ".." || segment.EndsWith('.') || segment.EndsWith(' '))
                return false;
        }
        return true;
    }

    private static bool IsValidSha256(string? value)
    {
        return value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    }

    private static ImmutableArray<MemoryFileStamp> NormalizeStamps(ImmutableArray<string> paths, IEnumerable<MemoryFileStamp>? stamps)
    {
        if (stamps is null)
            return [];
        var allowed = paths.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var builder = ImmutableArray.CreateBuilder<MemoryFileStamp>();
        foreach (var stamp in stamps)
        {
            var normalizedPath = stamp.Path.Trim().Replace('\\', '/');
            if (normalizedPath.StartsWith("./", StringComparison.Ordinal))
                normalizedPath = normalizedPath[2..];
            var hash = stamp.Hash.Trim().ToUpperInvariant();
            if (!allowed.Contains(normalizedPath) || !IsValidSha256(hash))
                throw new InvalidDataException("记忆的文件校验摘要无效。");
            if (seen.Add(normalizedPath))
                builder.Add(new(normalizedPath, hash));
        }
        return builder.ToImmutable();
    }

    /// <summary>Capture all notes owned by this conversation for a subsequent deletion confirmation.</summary>
    public SavedMemory[] NotesForDeletion(Guid id)
    {
        RejectLink(_root);
        return ReadNotes(id);
    }

    /// <summary>Store only the text explicitly confirmed by the user. Never called by a model tool.</summary>
    public SavedMemory Remember(TurnLocation source, MemoryScope scope, string text,
        MemoryKind kind = MemoryKind.Fact, IEnumerable<string>? paths = null,
        IEnumerable<MemoryFileStamp>? fileStamps = null, string? branch = null, string? commit = null, bool enabled = true)
    {
        text = text.Trim();
        if (!Enum.IsDefined(scope) || !Enum.IsDefined(kind) || text.Length is 0 or > 512 || text.Contains('\0'))
            throw new InvalidDataException("请填写 1 至 512 个字符并选择有效的记忆范围与类型。");
        var normalizedPaths = NormalizeMemoryPaths(paths);
        var normalizedStamps = kind == MemoryKind.Fact ? NormalizeStamps(normalizedPaths, fileStamps) : [];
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
        var now = DateTimeOffset.UtcNow;
        var resolvedBranch = kind == MemoryKind.Fact ? (branch ?? turn.Target.Branch) : null;
        var resolvedCommit = kind == MemoryKind.Fact ? (commit ?? turn.Target.Commit) : null;
        var item = new SavedMemory(Guid.NewGuid(), source, scope, text, now, turn.Target.Host, turn.Target.DirectoryId)
        {
            Kind = kind,
            Enabled = enabled,
            Paths = normalizedPaths,
            FileStamps = normalizedStamps,
            Branch = string.IsNullOrWhiteSpace(resolvedBranch) ? null : resolvedBranch.Trim(),
            Commit = string.IsNullOrWhiteSpace(resolvedCommit) ? null : resolvedCommit.Trim(),
            VerifiedAt = now
        };
        if (!IsValidMemory(source.ConversationId, item))
            throw new InvalidDataException("记忆元数据无效。");
        Save(file, notes.Append(item).ToArray(), File.Exists(file));
        return item;
    }

    /// <summary>Edit, toggle or re-verify an existing memory under the source conversation lease.</summary>
    public SavedMemory UpdateMemory(Guid source, Guid memory, MemoryUpdate update)
    {
        var path = PathFor(source);
        RejectLink(_root);
        RejectLink(path);
        using var lease = Reserve(path);
        var notes = ReadNotes(source);
        var index = Array.FindIndex(notes, n => n.Id == memory);
        if (index < 0)
            throw new InvalidDataException("这条记忆已不存在。");

        var current = notes[index];
        var turn = At(source, current.Source.Sequence);
        if (turn.Location != current.Source || turn.Answer is null || turn.NeedsReview)
            throw new InvalidDataException("记忆与来源轮次不一致。");

        var nextText = update.Text is null ? current.Text : update.Text.Trim();
        var nextScope = update.Scope ?? current.Scope;
        var nextKind = update.Kind ?? current.Kind;
        var nextEnabled = update.Enabled ?? current.Enabled;
        if (!Enum.IsDefined(nextScope) || !Enum.IsDefined(nextKind) || nextText.Length is 0 or > 512 || nextText.Contains('\0'))
            throw new InvalidDataException("请填写 1 至 512 个字符并选择有效的记忆范围与类型。");
        if (nextScope == MemoryScope.Workspace && string.IsNullOrEmpty(turn.Target.DirectoryId))
            throw new InvalidDataException("此工作区没有可核对的本机目录身份。");
        if (notes.Any(n => n.Id != memory && n.Text == nextText && n.Scope == nextScope))
            throw new InvalidDataException("这个范围已经保存过同一条记忆。");

        var nextPaths = update.Paths.HasValue ? NormalizeMemoryPaths(update.Paths.Value) : current.Paths;
        ImmutableArray<MemoryFileStamp> nextStamps;
        if (nextKind == MemoryKind.Preference)
        {
            nextStamps = [];
        }
        else if (update.FileStamps.HasValue)
        {
            nextStamps = NormalizeStamps(nextPaths, update.FileStamps.Value);
        }
        else
        {
            var pathSet = nextPaths.ToHashSet(StringComparer.Ordinal);
            nextStamps = [.. current.FileStamps.Where(s => pathSet.Contains(s.Path))];
        }

        var nextBranch = nextKind == MemoryKind.Preference
            ? null
            : update.RefreshVerification
                ? update.Branch
                : update.Branch ?? current.Branch;
        var nextCommit = nextKind == MemoryKind.Preference
            ? null
            : update.RefreshVerification
                ? update.Commit
                : update.Commit ?? current.Commit;

        var updated = current with
        {
            Scope = nextScope,
            Text = nextText,
            Kind = nextKind,
            Enabled = nextEnabled,
            Paths = nextPaths,
            FileStamps = nextStamps,
            Branch = string.IsNullOrWhiteSpace(nextBranch) ? null : nextBranch.Trim(),
            Commit = string.IsNullOrWhiteSpace(nextCommit) ? null : nextCommit.Trim(),
            VerifiedAt = update.RefreshVerification ? DateTimeOffset.UtcNow : current.VerifiedAt
        };
        if (!IsValidMemory(source, updated))
            throw new InvalidDataException("更新后的记忆无效。");

        notes[index] = updated;
        Save(Path.Combine(path, NotesFile), notes, replace: true);
        return updated;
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
    public SavedMemory[] Memories(Guid? conversation, WorkspaceBinding target, Action? skipped = null, bool enabledOnly = false)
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
                relevant.AddRange(matches.Where(m => !metadata.Excluded(m.Source.Sequence) && (!enabledOnly || m.Enabled)));
            }
            catch (DirectoryNotFoundException) { } // A concurrent deletion withdrew this source.
            catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
            {
                skipped?.Invoke();
            }
        }
        return [.. relevant.OrderByDescending(n => n.VerifiedAt).ThenByDescending(n => n.SavedAt)];
    }
}
