using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace Formlight.Agent.Core;

/// <summary>Freshness status of a saved memory relative to the current workspace state.</summary>
public enum MemoryValidity
{
    /// <summary>Verified against current branch and linked files, or a durable preference.</summary>
    Current,
    /// <summary>Branch, commit or linked file contents changed since last verification.</summary>
    NeedsReverification
}

/// <summary>A saved memory paired with its freshness evaluation for UI display and request recall.</summary>
public sealed record MemoryAssessment(SavedMemory Memory, MemoryValidity Validity, string? StaleReason = null)
{
    /// <summary>Whether the fact requires re-verification before being treated as current.</summary>
    public bool IsStale => Validity == MemoryValidity.NeedsReverification;
}

/// <summary>Signals from the current turn used to score and rank relevant memories.</summary>
public sealed record MemoryQuery(string Prompt, ImmutableArray<string> ReferencedPaths, Guid? ConversationId)
{
    /// <summary>Normalized tokens extracted from the prompt.</summary>
    public HashSet<string> Tokens { get; } = MemorySelection.Tokenize(Prompt);

    /// <summary>Code symbols and identifiers extracted from the prompt.</summary>
    public HashSet<string> Symbols { get; } = MemorySelection.ExtractSymbols(Prompt);

    /// <summary>Normalized referenced paths plus path-like tokens found in the prompt.</summary>
    public HashSet<string> Paths { get; } = CollectPaths(Prompt, ReferencedPaths);

    private static HashSet<string> CollectPaths(string prompt, ImmutableArray<string> referenced)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in referenced)
        {
            var normalized = Normalize(path);
            if (normalized.Length > 0)
                set.Add(normalized);
        }
        foreach (Match match in MemorySelection.PathLikePattern().Matches(prompt))
        {
            var normalized = Normalize(match.Value);
            if (normalized.Length > 0)
                set.Add(normalized);
        }
        return set;

        static string Normalize(string value)
        {
            var trimmed = value.Trim().Trim('`', '"', '\'').Replace('\\', '/');
            return trimmed.StartsWith("./", StringComparison.Ordinal) ? trimmed[2..] : trimmed;
        }
    }
}

/// <summary>One ranked memory candidate produced by relevance scoring.</summary>
public sealed record RankedMemory(MemoryAssessment Assessment, int Score, int QueryMatchScore);

/// <summary>Relevance ranking and tokenization shared by memory recall and candidate deduplication.</summary>
public static partial class MemorySelection
{
    private static readonly HashSet<string> StopWords = new(
    [
        "the", "and", "for", "with", "that", "this", "from", "have", "are", "was", "were", "what", "when", "where",
        "why", "how", "can", "will", "should", "into", "about", "check", "please", "use", "using"
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Order eligible memories by relevance to the current prompt, paths and symbols, then freshness and recency.</summary>
    public static ImmutableArray<RankedMemory> Rank(IEnumerable<MemoryAssessment> assessments, MemoryQuery query)
    {
        var ranked = new List<RankedMemory>();
        foreach (var item in assessments)
        {
            var memory = item.Memory;
            if (!memory.Enabled)
                continue;

            var queryMatch = ScoreQueryMatch(memory, query);
            // Skip stale facts that do not match the current question, paths or symbols.
            if (item.IsStale && queryMatch == 0)
                continue;

            var score = queryMatch;
            if (!item.IsStale)
                score += 15;
            if (memory.Kind == MemoryKind.Preference)
                score += 6;
            if (query.ConversationId is { } id && memory.Scope == MemoryScope.Conversation && memory.Source.ConversationId == id)
                score += 10;

            ranked.Add(new(item, score, queryMatch));
        }

        return [.. ranked
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.QueryMatchScore)
            .ThenBy(r => r.Assessment.IsStale)
            .ThenByDescending(r => r.Assessment.Memory.VerifiedAt)
            .ThenByDescending(r => r.Assessment.Memory.SavedAt)
            .ThenBy(r => r.Assessment.Memory.Id)];
    }

    private static int ScoreQueryMatch(SavedMemory memory, MemoryQuery query)
    {
        var score = 0;

        // 1. Exact or filename match on linked paths.
        foreach (var path in memory.Paths)
        {
            if (query.Paths.Contains(path) || query.Prompt.Contains(path, StringComparison.OrdinalIgnoreCase))
            {
                score += 60;
                continue;
            }
            var fileName = Path.GetFileName(path);
            if (!string.IsNullOrEmpty(fileName) &&
                (query.Paths.Any(p => Path.GetFileName(p).Equals(fileName, StringComparison.OrdinalIgnoreCase)) ||
                 query.Prompt.Contains(fileName, StringComparison.OrdinalIgnoreCase)))
            {
                score += 30;
            }
        }

        // 2. Shared code symbols (CamelCase, generics, snake_case, dotted names, backtick terms).
        if (query.Symbols.Count > 0)
        {
            var memorySymbols = ExtractSymbols(memory.Text);
            var matchedSymbols = 0;
            foreach (var symbol in memorySymbols)
            {
                if (query.Symbols.Contains(symbol))
                {
                    score += 28;
                    if (++matchedSymbols >= 4)
                        break;
                }
            }
        }

        // 3. Shared word and CJK bigram overlap.
        if (query.Tokens.Count > 0)
        {
            var memoryTokens = Tokenize(memory.Text);
            var matched = 0;
            foreach (var token in memoryTokens)
            {
                if (query.Tokens.Contains(token))
                {
                    score += 8;
                    if (++matched >= 8)
                        break;
                }
            }
        }

        return score;
    }

    internal static HashSet<string> ExtractSymbols(string text)
    {
        var symbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return symbols;

        foreach (Match match in BacktickSymbolPattern().Matches(text))
        {
            var value = match.Groups[1].Value.Trim();
            if (value.Length is >= 2 and <= 80 && !value.Contains(' '))
                symbols.Add(value);
        }
        foreach (Match match in IdentifierSymbolPattern().Matches(text))
        {
            var value = match.Value;
            if (value.Contains('_') || value.Contains('.') || value.Contains('<') ||
                (value.Any(char.IsUpper) && value.Any(char.IsLower) && value.Skip(1).Any(char.IsUpper)))
            {
                symbols.Add(value);
            }
        }
        return symbols;
    }

    internal static HashSet<string> Tokenize(string text)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text))
            return tokens;

        foreach (Match match in WordTokenPattern().Matches(text))
        {
            var token = match.Value.ToLowerInvariant();
            if (token.Length >= 2 && !StopWords.Contains(token))
                tokens.Add(token);
        }

        // Add CJK bigrams so Chinese questions match Chinese memories without external segmenters.
        var cjkStart = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isCjk = i < text.Length && IsCjk(text[i]);
            if (isCjk && cjkStart < 0)
            {
                cjkStart = i;
            }
            else if (!isCjk && cjkStart >= 0)
            {
                var run = text[cjkStart..i];
                if (run.Length == 1)
                {
                    tokens.Add(run);
                }
                else
                {
                    for (var j = 0; j < run.Length - 1; j++)
                        tokens.Add(run.Substring(j, 2));
                }
                cjkStart = -1;
            }
        }
        return tokens;
    }

    private static bool IsCjk(char ch)
    {
        return ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF');
    }

    [GeneratedRegex(@"`([^`\r\n]{2,80})`")]
    private static partial Regex BacktickSymbolPattern();

    [GeneratedRegex(@"\b[A-Za-z_][A-Za-z0-9_]*(?:<[A-Za-z0-9_,\s]+>)?(?:\.[A-Za-z_][A-Za-z0-9_]*)*\b")]
    private static partial Regex IdentifierSymbolPattern();

    [GeneratedRegex(@"[A-Za-z0-9_]{2,}")]
    private static partial Regex WordTokenPattern();

    [GeneratedRegex(@"[A-Za-z0-9_\u4E00-\u9FFF./\\-]+\.[A-Za-z0-9]{1,8}")]
    internal static partial Regex PathLikePattern();
}
