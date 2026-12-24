using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Category of saved text matched by local history search or fetched on demand.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<HistorySnippetKind>))]
public enum HistorySnippetKind
{
    /// <summary>User-assigned conversation display title.</summary>
    Title,
    /// <summary>Turn user prompt.</summary>
    Prompt,
    /// <summary>Saved in-turn correction or steering instruction.</summary>
    Instruction,
    /// <summary>Published final or inherited answer.</summary>
    Answer,
    /// <summary>Saved incomplete answer draft.</summary>
    PartialAnswer,
    /// <summary>Referenced workspace file path from attachments, review scope, tool calls or Git changes.</summary>
    FilePath,
    /// <summary>Saved tool call arguments or command text.</summary>
    ToolCall,
    /// <summary>Saved tool execution output.</summary>
    ToolResult
}

/// <summary>Stable address of one saved segment used for on-demand full-text reads.</summary>
public sealed record HistorySegmentKey(
    TurnLocation Location,
    HistorySnippetKind Kind,
    string? CallId = null,
    int Index = 0);

/// <summary>Boundary and scope filter shared by Web history search and model history retrieval.</summary>
public sealed record HistorySearchScope
{
    // Separate model access from the user's local browser. Never accept scope fields from tool arguments.
    internal Guid? ActiveTurn { get; init; }

    /// <summary>Only previous, verified evidence from the current physical workspace.</summary>
    public static HistorySearchScope ForModel(TurnRecord current)
    {
        return new()
        {
            ActiveTurn = current.TurnId,
            Host = current.Target.Host,
            DirectoryId = current.Target.DirectoryId,
            ConversationId = string.IsNullOrEmpty(current.Target.DirectoryId) ? current.ConversationId : null,
            Kinds = [HistorySnippetKind.Prompt, HistorySnippetKind.Answer, HistorySnippetKind.Instruction,
                HistorySnippetKind.ToolResult, HistorySnippetKind.FilePath]
        };
    }

    internal bool Permits(TurnRecord turn, ConversationMetadata metadata)
    {
        return ActiveTurn is null ||
            (turn.TurnId != ActiveTurn && !metadata.Excluded(turn.Sequence) && !metadata.StaleSummary(turn) &&
             turn.Result.Status == TurnStatus.Completed && !turn.NeedsReview);
    }

    /// <summary>Restrict results to a single conversation.</summary>
    public Guid? ConversationId { get; init; }

    /// <summary>Restrict results to one logical project identifier.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Restrict results to one host identity (for example local:MACHINE).</summary>
    public string? Host { get; init; }

    /// <summary>Restrict results to one verified physical directory identity.</summary>
    public string? DirectoryId { get; init; }

    /// <summary>Optional allow-list of conversations visible to the caller.</summary>
    public ImmutableHashSet<Guid>? AllowedConversations { get; init; }

    /// <summary>Optional filter to specific snippet kinds; empty searches all kinds.</summary>
    public ImmutableHashSet<HistorySnippetKind> Kinds { get; init; } = [];

    /// <summary>Whether archived conversations participate in search and segment reads.</summary>
    public bool IncludeArchived { get; init; } = true;
}

/// <summary>Scoped, paged local history search request.</summary>
public sealed record HistorySearchQuery(
    string Text,
    HistorySearchScope? Scope = null,
    int Offset = 0,
    int Limit = 20,
    int ExcerptLength = 160)
{
    /// <summary>Maximum number of hits returned per page.</summary>
    public const int MaxLimit = 100;

    /// <summary>Maximum UTF-16 length of one query string.</summary>
    public const int MaxQueryLength = 256;

    /// <summary>Maximum UTF-16 length of one returned excerpt.</summary>
    public const int MaxExcerptLength = 512;
}

/// <summary>One bounded excerpt hit returned by search before any full-text read.</summary>
public sealed record HistorySearchHit(
    HistorySegmentKey Segment,
    string ProjectId,
    string ConversationTitle,
    bool Archived,
    DateTimeOffset TurnStartedAt,
    string? ToolName,
    string? Path,
    int MatchStart,
    int MatchLength,
    int SourceLength,
    string Excerpt,
    int ExcerptStart,
    bool ExcerptTruncated,
    bool SourceTruncated);

/// <summary>One page of local history search hits and scan counters.</summary>
public sealed record HistorySearchPage(
    ImmutableArray<HistorySearchHit> Hits,
    int Offset,
    int Limit,
    bool HasMore,
    int ScannedConversations,
    int ScannedTurns,
    int SkippedConversations);

/// <summary>On-demand full or sliced text read for one previously located history segment.</summary>
public sealed record HistorySegmentRead(
    HistorySegmentKey Segment,
    string ProjectId,
    string ConversationTitle,
    DateTimeOffset TurnStartedAt,
    string? ToolName,
    string? Path,
    int Start,
    int End,
    int TotalLength,
    string Text,
    bool Truncated,
    bool SourceTruncated);
