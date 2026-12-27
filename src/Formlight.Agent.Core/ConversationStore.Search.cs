using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Formlight.Agent.Core;

public sealed partial class ConversationStore
{
    private readonly record struct IndexedSegment(
        HistorySegmentKey Key,
        string Text,
        string? ToolName,
        string? Path,
        bool SourceTruncated);

    private readonly record struct ConversationCandidate(
        Guid Id,
        string DirectoryPath,
        TurnRecord Latest,
        ConversationMetadata Metadata,
        string DisplayTitle);

    /// <summary>Search saved local history within the requested scope, returning bounded excerpts only.</summary>
    public HistorySearchPage SearchHistory(HistorySearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var term = ToolReceiptText.NormalizeNewlines(query.Text ?? "").Trim();
        if (term.Length is < 1 or > HistorySearchQuery.MaxQueryLength || !ToolReceiptText.IsWellFormedUtf16(term))
            throw new InvalidDataException($"搜索词需为 1 至 {HistorySearchQuery.MaxQueryLength} 个有效字符。");
        if (query.Offset < 0)
            throw new InvalidDataException("分页偏移不能小于 0。");
        if (query.Limit is < 1 or > HistorySearchQuery.MaxLimit)
            throw new InvalidDataException($"每页结果数量需在 1 至 {HistorySearchQuery.MaxLimit} 之间。");
        if (query.ExcerptLength is < 24 or > HistorySearchQuery.MaxExcerptLength)
            throw new InvalidDataException($"摘录长度需在 24 至 {HistorySearchQuery.MaxExcerptLength} 之间。");

        var scope = query.Scope ?? new HistorySearchScope();
        RejectLink(_root);
        if (!Directory.Exists(_root))
            return new([], query.Offset, query.Limit, false, 0, 0, 0);

        var (candidates, skippedConversations) = CollectSearchCandidates(scope, cancellationToken);
        var hits = ImmutableArray.CreateBuilder<HistorySearchHit>();
        var targetCount = query.Offset + query.Limit + 1;
        var matchedTotal = 0;
        var hasMore = false;
        var scannedConversations = 0;
        var scannedTurns = 0;
        var termHasNewline = term.Contains('\n');

        var rawBuf = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var charBuf = ArrayPool<char>.Shared.Rent(32 * 1024);
        var innerUtf8Buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var innerCharBuf = ArrayPool<char>.Shared.Rent(32 * 1024);

        try
        {
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scannedConversations++;

                if (IncludesKind(scope, HistorySnippetKind.Title) && candidate.Metadata.Title is { } customTitle)
                {
                    var key = new HistorySegmentKey(candidate.Latest.Location, HistorySnippetKind.Title);
                    if (TryBuildHit(key, customTitle, term, query.ExcerptLength, candidate.Latest.Target.ProjectId,
                        candidate.DisplayTitle, candidate.Metadata.Archived, candidate.Latest.StartedAt,
                        toolName: null, path: null, sourceTruncated: false, out var titleHit))
                    {
                        if (RecordHit(titleHit, hits, query.Offset, targetCount, ref matchedTotal, ref hasMore))
                            break;
                    }
                }

                if (scope.Kinds.Count == 1 && scope.Kinds.Contains(HistorySnippetKind.Title))
                    continue;

                var count = candidate.Latest.Sequence;
                for (var number = count; number >= 1; --number)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    TurnRecord turn;
                    if (number == count)
                    {
                        turn = candidate.Latest;
                        scannedTurns++;
                    }
                    else
                    {
                        var file = FileFor(candidate.DirectoryPath, number);
                        int length;
                        try
                        {
                            length = ReadFileBytes(file, ref rawBuf);
                        }
                        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
                        {
                            // Concurrent deletion withdrew this conversation mid-scan.
                            break;
                        }
                        catch (Exception error) when (error is InvalidDataException or UnauthorizedAccessException)
                        {
                            skippedConversations++;
                            break;
                        }

                        scannedTurns++;
                        var payload = rawBuf.AsSpan(0, length);
                        if (!termHasNewline && !MaybeContainsTerm(payload, term.AsSpan(), ref charBuf, ref innerUtf8Buf, ref innerCharBuf))
                            continue;

                        try
                        {
                            turn = JsonSerializer.Deserialize<TurnRecord>(payload, Json)
                                ?? throw new InvalidDataException("Invalid conversation data.");
                            if (turn.ConversationId != candidate.Id || turn.Sequence != number || turn.TurnId == Guid.Empty)
                                throw new InvalidDataException("Invalid conversation history.");
                        }
                        catch (Exception error) when (error is JsonException or InvalidDataException)
                        {
                            skippedConversations++;
                            break;
                        }
                    }

                    if (!MatchesScope(turn.Target, candidate.Metadata, scope) || !scope.Permits(turn, candidate.Metadata))
                        continue;

                    foreach (var segment in EnumerateTurnSegments(turn, scope))
                    {
                        if (!TryBuildHit(segment.Key, segment.Text, term, query.ExcerptLength,
                            turn.Target.ProjectId, candidate.DisplayTitle, candidate.Metadata.Archived,
                            turn.StartedAt, segment.ToolName, segment.Path, segment.SourceTruncated, out var hit))
                        {
                            continue;
                        }

                        if (RecordHit(hit, hits, query.Offset, targetCount, ref matchedTotal, ref hasMore))
                        {
                            return new(hits.ToImmutable(), query.Offset, query.Limit, hasMore,
                                scannedConversations, scannedTurns, skippedConversations);
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBuf);
            ArrayPool<char>.Shared.Return(charBuf);
            ArrayPool<byte>.Shared.Return(innerUtf8Buf);
            ArrayPool<char>.Shared.Return(innerCharBuf);
        }

        return new(hits.ToImmutable(), query.Offset, query.Limit, hasMore,
            scannedConversations, scannedTurns, skippedConversations);
    }

    /// <summary>Read full or sliced text on demand for one segment after re-verifying source existence and scope.</summary>
    public HistorySegmentRead ReadHistorySegment(HistorySegmentKey key, int start = 0, int? maxLength = null,
        HistorySearchScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (start < 0)
            throw new InvalidDataException("读取起始位置不能小于 0。");
        if (maxLength is <= 0)
            throw new InvalidDataException("读取长度必须大于 0。");

        var origin = key.Location;
        if (scope?.ConversationId is { } onlyConversation && onlyConversation != origin.ConversationId)
            throw new InvalidDataException("目标对话不在当前允许的检索范围内。");
        if (scope?.AllowedConversations is { } allowed && !allowed.Contains(origin.ConversationId))
            throw new InvalidDataException("目标对话不在当前允许的检索范围内。");

        TurnRecord turn;
        ConversationMetadata metadata;
        try
        {
            turn = At(origin.ConversationId, origin.Sequence);
            metadata = ReadMetadata(origin.ConversationId);
        }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException("原对话已删除或找不到该记录，无法读取原文。", error);
        }

        if (turn.Location != origin)
            throw new InvalidDataException("来源轮次标识不一致，无法读取原文。");
        if (!IncludesKind(scope, key.Kind) || scope is not null &&
            (!MatchesScope(turn.Target, metadata, scope) || !scope.Permits(turn, metadata)))
        {
            throw new InvalidDataException("目标对话不在当前允许的检索范围内。");
        }

        var title = scope?.ActiveTurn is null ? metadata.Title ?? DerivePromptTitle(turn) : "";
        IndexedSegment? resolved = null;
        if (key.Kind == HistorySnippetKind.Title)
        {
            if (key.CallId is null && key.Index == 0 && metadata.Title is { } customTitle)
                resolved = new(key, customTitle, null, null, false);
        }
        else
        {
            foreach (var segment in EnumerateTurnSegments(turn, scope))
            {
                if (segment.Key == key)
                {
                    resolved = segment;
                    break;
                }
            }
        }

        if (resolved is not { } found)
            throw new InvalidDataException("找不到对应的历史片段，无法读取原文。");

        var text = found.Text;
        if (start > text.Length || !Utf16Text.IsBoundary(text, start))
            throw new InvalidDataException("读取起始偏移超出范围或位于字符代理对中间。");

        var end = maxLength is { } budget
            ? Utf16Text.PrefixEnd(text, start + Math.Min(text.Length - start, budget))
            : text.Length;
        if (end < start)
            end = start;
        var slice = text[start..end];
        var truncated = start > 0 || end < text.Length;
        return new(found.Key, turn.Target.ProjectId, title, turn.StartedAt, found.ToolName, found.Path,
            start, end, text.Length, slice, truncated, found.SourceTruncated);
    }

    private (List<ConversationCandidate> Candidates, int Skipped) CollectSearchCandidates(
        HistorySearchScope scope, CancellationToken token)
    {
        List<ConversationCandidate> candidates = [];
        var skipped = 0;

        IEnumerable<string> directories;
        if (scope.ConversationId is { } single)
        {
            var singlePath = PathFor(single);
            directories = Directory.Exists(singlePath) ? [singlePath] : [];
        }
        else
        {
            directories = Directory.EnumerateDirectories(_root);
        }

        foreach (var path in directories)
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileName(path), "N", out var id))
                continue;
            if (scope.AllowedConversations is { } allowed && !allowed.Contains(id))
                continue;

            try
            {
                var latest = Recent(id).FirstOrDefault();
                if (latest is null)
                    continue;
                var metadata = ReadMetadata(id);
                if (!MatchesScope(latest.Target, metadata, scope))
                    continue;
                var displayTitle = scope.ActiveTurn is null ? metadata.Title ?? DerivePromptTitle(latest) : "";
                candidates.Add(new(id, path, latest, metadata, displayTitle));
            }
            catch (IOException error) when (error is DirectoryNotFoundException or FileNotFoundException)
            {
                // Conversation deleted concurrently.
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                skipped++;
            }
        }

        candidates.Sort(static (left, right) =>
        {
            var cmp = right.Latest.StartedAt.CompareTo(left.Latest.StartedAt);
            return cmp != 0 ? cmp : left.Id.CompareTo(right.Id);
        });
        return (candidates, skipped);
    }

    private static bool MatchesScope(WorkspaceBinding target, ConversationMetadata metadata, HistorySearchScope scope)
    {
        return (scope.IncludeArchived || !metadata.Archived) &&
            (scope.ProjectId is null || target.ProjectId == scope.ProjectId) &&
            (scope.Host is null || target.Host == scope.Host) &&
            (scope.DirectoryId is null || target.DirectoryId == scope.DirectoryId);
    }

    private static bool IncludesKind(HistorySearchScope? scope, HistorySnippetKind kind)
    {
        return scope is null || scope.Kinds.IsEmpty || scope.Kinds.Contains(kind);
    }

    private static IEnumerable<IndexedSegment> EnumerateTurnSegments(TurnRecord turn, HistorySearchScope? scope)
    {
        var location = turn.Location;

        if (IncludesKind(scope, HistorySnippetKind.Prompt) && !string.IsNullOrWhiteSpace(turn.Prompt))
        {
            yield return new(new(location, HistorySnippetKind.Prompt),
                ToolReceiptText.NormalizeNewlines(turn.Prompt), null, null, false);
        }

        if (IncludesKind(scope, HistorySnippetKind.Instruction))
        {
            for (var i = 0; i < turn.Instructions.Length; i++)
            {
                var text = turn.Instructions[i].Text;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return new(new(location, HistorySnippetKind.Instruction, Index: i),
                        ToolReceiptText.NormalizeNewlines(text), null, null, false);
                }
            }
        }

        if (IncludesKind(scope, HistorySnippetKind.Answer) && !string.IsNullOrWhiteSpace(turn.Answer))
        {
            yield return new(new(location, HistorySnippetKind.Answer),
                ToolReceiptText.NormalizeNewlines(turn.Answer), null, null, false);
        }

        if (IncludesKind(scope, HistorySnippetKind.PartialAnswer) && turn.Result.Partial is { Text.Length: > 0 } partial)
        {
            yield return new(new(location, HistorySnippetKind.PartialAnswer),
                ToolReceiptText.NormalizeNewlines(partial.Text), null, null, true);
        }

        if (IncludesKind(scope, HistorySnippetKind.FilePath))
        {
            var turnPaths = ToolReceiptText.ExtractTurnPaths(turn);
            for (var i = 0; i < turnPaths.Length; i++)
            {
                yield return new(new(location, HistorySnippetKind.FilePath, Index: i),
                    turnPaths[i], null, turnPaths[i], false);
            }
        }

        var includeToolPaths = IncludesKind(scope, HistorySnippetKind.FilePath);
        var includeToolCalls = IncludesKind(scope, HistorySnippetKind.ToolCall);
        var includeToolResults = IncludesKind(scope, HistorySnippetKind.ToolResult);
        if (!includeToolPaths && !includeToolCalls && !includeToolResults)
            yield break;

        var receipts = ToolReceiptText.EnumerateReceipts(turn);
        foreach (var receipt in receipts)
        {
            // Never recursively index prior retrievals or promote saved skill/web bodies to model history.
            if (scope?.ActiveTurn is not null && receipt.ToolName is not ("read_file" or "read_image" or "find_files" or "search_text" or "bash" or "commit_patch"))
                continue;
            if (includeToolPaths)
            {
                for (var p = 0; p < receipt.Paths.Length; p++)
                {
                    // Combine receipt index and path ordinal in a deterministic unique index.
                    var keyIndex = receipt.Index * 1024 + p;
                    yield return new(new(location, HistorySnippetKind.FilePath, receipt.CallId, keyIndex),
                        receipt.Paths[p], receipt.ToolName, receipt.Paths[p], false);
                }
            }

            if (includeToolCalls && !string.IsNullOrWhiteSpace(receipt.Summary))
            {
                yield return new(new(location, HistorySnippetKind.ToolCall, receipt.CallId, receipt.Index),
                    receipt.Summary, receipt.ToolName, receipt.Paths.FirstOrDefault(), false);
            }

            if (includeToolResults && !string.IsNullOrWhiteSpace(receipt.Text))
            {
                yield return new(new(location, HistorySnippetKind.ToolResult, receipt.CallId, receipt.Index),
                    receipt.Text, receipt.ToolName, receipt.Paths.FirstOrDefault(), receipt.Truncated);
            }
        }
    }

    private static bool TryBuildHit(
        HistorySegmentKey key,
        string text,
        string term,
        int excerptLength,
        string projectId,
        string conversationTitle,
        bool archived,
        DateTimeOffset startedAt,
        string? toolName,
        string? path,
        bool sourceTruncated,
        out HistorySearchHit hit)
    {
        var index = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            hit = default!;
            return false;
        }

        var (excerpt, excerptStart, excerptTruncated) = BuildExcerpt(text, index, term.Length, excerptLength);
        hit = new(key, projectId, conversationTitle, archived, startedAt, toolName, path,
            index, term.Length, text.Length, excerpt, excerptStart, excerptTruncated, sourceTruncated);
        return true;
    }

    private static (string Excerpt, int Start, bool Truncated) BuildExcerpt(string text, int matchStart, int matchLength, int limit)
    {
        if (text.Length <= limit)
            return (text, 0, false);

        var context = Math.Max(0, (limit - Math.Min(limit, matchLength)) / 2);
        var rawStart = Math.Max(0, matchStart - context);
        if (rawStart + limit > text.Length)
            rawStart = Math.Max(0, text.Length - limit);
        var start = Utf16Text.SuffixStart(text, rawStart);
        var rawEnd = Math.Min(text.Length, start + limit);
        var end = Utf16Text.PrefixEnd(text, rawEnd);
        if (end < start)
            end = start;

        var body = text[start..end];
        var prefix = start > 0 ? "…" : "";
        var suffix = end < text.Length ? "…" : "";
        return (prefix + body + suffix, start, start > 0 || end < text.Length);
    }

    private static bool RecordHit(HistorySearchHit hit, ImmutableArray<HistorySearchHit>.Builder page,
        int offset, int targetCount, ref int matchedTotal, ref bool hasMore)
    {
        matchedTotal++;
        if (matchedTotal <= offset)
            return false;
        if (matchedTotal >= targetCount)
        {
            hasMore = true;
            return true;
        }
        page.Add(hit);
        return false;
    }

    // Fast low-allocation pre-scan: skips diagnostics/recording/settings and unescapes JSON strings into pooled buffers.
    private static bool MaybeContainsTerm(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> term,
        ref char[] charBuf, ref byte[] innerUtf8Buf, ref char[] innerCharBuf)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                    continue;
                if (reader.ValueTextEquals("diagnostics"u8) || reader.ValueTextEquals("recording"u8) ||
                    reader.ValueTextEquals("settings"u8) || reader.ValueTextEquals("priorCosts"u8) ||
                    reader.ValueTextEquals("followUps"u8))
                {
                    reader.Read();
                    reader.Skip();
                    continue;
                }

                var isNestedJson = reader.ValueTextEquals("content"u8) || reader.ValueTextEquals("arguments"u8);
                var isSearchable = isNestedJson || reader.ValueTextEquals("prompt"u8) || reader.ValueTextEquals("text"u8) ||
                    reader.ValueTextEquals("answer"u8) || reader.ValueTextEquals("path"u8) || reader.ValueTextEquals("previous"u8) ||
                    reader.ValueTextEquals("skillSource"u8) || reader.ValueTextEquals("attachmentLabels"u8) ||
                    reader.ValueTextEquals("included"u8) || reader.ValueTextEquals("omitted"u8);
                if (!isSearchable)
                    continue;

                reader.Read();
                if (reader.TokenType == JsonTokenType.String)
                {
                    if (StringTokenMatches(ref reader, term, isNestedJson, ref charBuf, ref innerUtf8Buf, ref innerCharBuf))
                        return true;
                }
                else if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.String &&
                            StringTokenMatches(ref reader, term, false, ref charBuf, ref innerUtf8Buf, ref innerCharBuf))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }
        catch (JsonException)
        {
            // Fall through to full deserialization so malformed turns are reported via SkippedConversations.
            return true;
        }
    }

    private static bool StringTokenMatches(ref Utf8JsonReader reader, ReadOnlySpan<char> term, bool maybeNestedJson,
        ref char[] charBuf, ref byte[] innerUtf8Buf, ref char[] innerCharBuf)
    {
        var needed = reader.ValueSpan.Length;
        if (needed > charBuf.Length)
        {
            ArrayPool<char>.Shared.Return(charBuf);
            charBuf = ArrayPool<char>.Shared.Rent(needed);
        }
        var count = reader.CopyString(charBuf);
        var text = charBuf.AsSpan(0, count);
        if (text.Contains(term, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!maybeNestedJson || text.Length < 2 || text[0] != '{')
            return false;

        var maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes > innerUtf8Buf.Length)
        {
            ArrayPool<byte>.Shared.Return(innerUtf8Buf);
            innerUtf8Buf = ArrayPool<byte>.Shared.Rent(maxBytes);
        }
        var byteLength = Encoding.UTF8.GetBytes(text, innerUtf8Buf);
        try
        {
            var inner = new Utf8JsonReader(innerUtf8Buf.AsSpan(0, byteLength));
            while (inner.Read())
            {
                if (inner.TokenType != JsonTokenType.String)
                    continue;
                var innerNeeded = inner.ValueSpan.Length;
                if (innerNeeded > innerCharBuf.Length)
                {
                    ArrayPool<char>.Shared.Return(innerCharBuf);
                    innerCharBuf = ArrayPool<char>.Shared.Rent(innerNeeded);
                }
                var innerCount = inner.CopyString(innerCharBuf);
                if (innerCharBuf.AsSpan(0, innerCount).Contains(term, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (JsonException) { }
        return false;
    }
}
