using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;

namespace Formlight.Agent.Core;

/// <summary>One locally proposed memory extracted from a completed turn. Never injected before explicit user confirmation.</summary>
public sealed record MemoryCandidate(
    string Text,
    MemoryKind Kind,
    MemoryScope SuggestedScope,
    ImmutableArray<string> Paths,
    ImmutableArray<Guid> ConflictsWith,
    string? ConflictReason,
    ImmutableArray<string> SensitiveWarnings);

/// <summary>Candidate extraction output, including deduplication count and reason when extraction did not run.</summary>
public sealed record MemoryProposalResult(
    ImmutableArray<MemoryCandidate> Candidates,
    int DeduplicatedCount,
    string? SuppressedReason = null);

/// <summary>Deterministic local extraction of candidate memories, deduplication, conflict hints and secret checks.</summary>
public static partial class MemoryCandidates
{
    private const int MaxCandidates = 3;
    private const int MaxCandidateChars = 280;

    private static readonly string[] PreferenceCues =
    [
        "以后", "默认", "优先", "总是", "始终", "不要", "请勿", "禁止", "避免", "记住", "约定", "偏好", "规范",
        "always ", "never ", "prefer ", "avoid ", "instead of", "by default", "remember ", "convention", "do not ", "don't "
    ];

    private static readonly string[] FactCues =
    [
        "原因", "因为", "决定", "结论", "入口", "位于", "依赖", "改为", "避免", "使用", "需要", "构建", "测试",
        "because", "decided", "reason", "entry point", "located in", "uses ", "use ", "requires ", "avoids ", "built with", "tested with"
    ];

    private static readonly string[] NegationCues =
    [
        "不要", "请勿", "禁止", "避免", "不用", "不再", "改用", "而非", "而不是",
        "never", "avoid", "don't", "do not", "instead of", "not "
    ];

    private static readonly (string Left, string Right)[] ContrastingPairs =
    [
        ("debug", "release"),
        ("powershell", "bash"),
        ("pwsh", "bash"),
        ("xunit", "mstest"),
        ("nunit", "mstest"),
        ("nunit", "xunit"),
        ("sync", "async"),
        ("tabs", "spaces"),
        ("http", "https")
    ];

    /// <summary>Check whether candidate extraction was disabled for this turn by policy or mode.</summary>
    public static bool AllowedForTurn(TurnRecord turn, bool currentPolicyPropose = true)
    {
        if (turn.Review is not null || turn.Planning || turn.AutomaticJob.HasValue || turn.Answer is null || turn.NeedsReview ||
            turn.Inherited is not null || ContextCheckpoint.Focus(turn.Prompt) is not null)
        {
            return false;
        }
        var recorded = turn.Settings.FirstOrDefault(s => s.Name == "proposeMemories");
        return recorded is not null ? !recorded.Value.Equals("False", StringComparison.OrdinalIgnoreCase) : currentPolicyPropose;
    }

    /// <summary>Extract bounded, deduplicated candidate memories locally with zero extra model requests.</summary>
    public static MemoryProposalResult Extract(TurnRecord turn, IReadOnlyList<SavedMemory> existing, bool proposeEnabled = true)
    {
        if (turn.Review is not null)
            return new([], 0, "只读审查模式不产出候选记忆。");
        if (turn.Answer is null || turn.NeedsReview || turn.Inherited is not null || ContextCheckpoint.Focus(turn.Prompt) is not null)
            return new([], 0, "仅从已完成的普通问答提取候选记忆。");
        var recorded = turn.Settings.FirstOrDefault(s => s.Name == "proposeMemories");
        if (!proposeEnabled || recorded?.Value.Equals("False", StringComparison.OrdinalIgnoreCase) == true)
            return new([], 0, "当前策略已关闭候选记忆生成。");

        var touchedPaths = CollectPaths(turn);
        var defaultScope = string.IsNullOrEmpty(turn.Target.DirectoryId) ? MemoryScope.Conversation : MemoryScope.Workspace;
        var raw = new List<(string Text, MemoryKind Kind, ImmutableArray<string> Paths, int Score)>();

        // 1. User mid-turn corrections and explicit preference statements in the prompt.
        foreach (var instruction in turn.Instructions)
        {
            if (ContextCheckpoint.Focus(instruction.Text) is not null)
                continue;
            foreach (var sentence in SplitStatements(instruction.Text))
            {
                if (sentence.Length >= 6)
                    raw.Add((sentence, MemoryKind.Preference, MatchPaths(sentence, touchedPaths), 90));
            }
        }
        foreach (var sentence in SplitStatements(turn.Prompt))
        {
            if (sentence.Length >= 8 && ContainsAny(sentence, PreferenceCues))
                raw.Add((sentence, MemoryKind.Preference, MatchPaths(sentence, touchedPaths), 75));
        }

        // 2. Concise repository facts and decisions from the verified answer.
        foreach (var sentence in SplitStatements(turn.Answer))
        {
            if (sentence.Length < 10)
                continue;
            var paths = MatchPaths(sentence, touchedPaths);
            var hasSymbol = HasCodeSymbol(sentence);
            var hasFactCue = ContainsAny(sentence, FactCues);
            var hasPrefCue = ContainsAny(sentence, PreferenceCues);
            var score = (paths.Length > 0 ? 45 : 0) + (hasSymbol ? 25 : 0) + (hasFactCue ? 20 : 0) + (hasPrefCue ? 15 : 0);
            if (score < 35)
                continue;
            var kind = hasPrefCue && paths.IsEmpty && !hasFactCue ? MemoryKind.Preference : MemoryKind.Fact;
            var linked = kind == MemoryKind.Fact
                ? (!paths.IsEmpty ? paths : touchedPaths.Length is > 0 and <= 3 ? touchedPaths : [])
                : paths;
            raw.Add((sentence, kind, linked, score));
        }

        var accepted = new List<MemoryCandidate>();
        var deduplicated = 0;
        var acceptedTokens = new List<HashSet<string>>();

        foreach (var (rawText, kind, paths, _) in raw.OrderByDescending(r => r.Score).ThenBy(r => r.Text.Length))
        {
            var text = TrimStatement(rawText);
            if (text.Length < 6)
                continue;
            var tokens = MemorySelection.Tokenize(text);
            if (tokens.Count == 0)
                continue;

            if (IsDuplicateOfSaved(text, tokens, existing) ||
                acceptedTokens.Any(seen => Jaccard(tokens, seen) >= 0.78))
            {
                deduplicated++;
                continue;
            }

            var (conflicts, reason) = DetectConflicts(text, tokens, paths, existing);
            var sensitive = DetectSensitive(text);
            accepted.Add(new(text, kind, defaultScope, paths, conflicts, reason, sensitive));
            acceptedTokens.Add(tokens);
            if (accepted.Count >= MaxCandidates)
                break;
        }

        return new([.. accepted], deduplicated);
    }

    /// <summary>Collect verified workspace-relative paths referenced by tool calls, diffs or attachments in this turn.</summary>
    public static ImmutableArray<string> CollectPaths(TurnRecord turn)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var paths = ImmutableArray.CreateBuilder<string>();
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;
            var normalized = candidate.Trim().Replace('\\', '/');
            if (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized[2..];
            if (ConversationStore.IsValidMemoryPath(normalized) && seen.Add(normalized) && paths.Count < SavedMemory.MaxPaths)
                paths.Add(normalized);
        }

        if (turn.Result.Changes is { } changes)
        {
            foreach (var file in changes.Files)
                Add(file.Path);
        }
        foreach (var receipt in ToolReceiptText.EnumerateReceipts(turn))
        {
            foreach (var path in receipt.Paths)
                Add(path);
        }
        foreach (var label in turn.AttachmentLabels)
        {
            var split = label.IndexOf(" · ", StringComparison.Ordinal);
            var prefix = split > 0 ? label[..split] : label;
            var colon = prefix.LastIndexOf(':');
            var maybePath = colon > 0 && prefix[(colon + 1)..].All(c => char.IsAsciiDigit(c) || c == '-')
                ? prefix[..colon] : prefix;
            if (maybePath.Contains('/') || maybePath.Contains('.'))
                Add(maybePath);
        }
        return paths.ToImmutable();
    }

    /// <summary>Scan proposed or user-edited memory text for likely credentials, keys, tokens or secrets.</summary>
    public static ImmutableArray<string> DetectSensitive(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        var warnings = new List<string>();
        if (PrivateKeyPattern().IsMatch(text))
            warnings.Add("检测到私钥块标记");
        if (KnownTokenPrefixPattern().IsMatch(text))
            warnings.Add("检测到疑似 API 密钥或访问令牌");
        if (BearerOrJwtPattern().IsMatch(text))
            warnings.Add("检测到疑似 Bearer/JWT 凭据");
        if (SecretAssignmentPattern().IsMatch(text))
            warnings.Add("检测到疑似密钥或密码赋值");
        if (warnings.Count == 0 && HighEntropyTokenPattern().IsMatch(text))
            warnings.Add("检测到疑似高熵随机令牌");
        return [.. warnings];
    }

    private static bool IsDuplicateOfSaved(string text, HashSet<string> tokens, IReadOnlyList<SavedMemory> existing)
    {
        var normalized = NormalizeForCompare(text);
        foreach (var saved in existing)
        {
            if (NormalizeForCompare(saved.Text) == normalized)
                return true;
            var savedTokens = MemorySelection.Tokenize(saved.Text);
            if (savedTokens.Count > 0 && Jaccard(tokens, savedTokens) >= 0.82 &&
                HasNegation(text) == HasNegation(saved.Text))
            {
                return true;
            }
        }
        return false;
    }

    private static (ImmutableArray<Guid> Ids, string? Reason) DetectConflicts(string text, HashSet<string> tokens,
        ImmutableArray<string> candidatePaths, IReadOnlyList<SavedMemory> existing)
    {
        var conflicts = ImmutableArray.CreateBuilder<Guid>();
        string? firstReason = null;
        var candidateNeg = HasNegation(text);
        var candidateLower = text.ToLowerInvariant();

        foreach (var saved in existing)
        {
            var savedTokens = MemorySelection.Tokenize(saved.Text);
            if (savedTokens.Count == 0)
                continue;
            var overlap = Jaccard(tokens, savedTokens);
            var sharedPath = !candidatePaths.IsEmpty && saved.Paths.Any(p => candidatePaths.Contains(p, StringComparer.Ordinal));
            var sharedSymbols = MemorySelection.ExtractSymbols(text).Intersect(MemorySelection.ExtractSymbols(saved.Text), StringComparer.OrdinalIgnoreCase).Any();
            var related = sharedPath || sharedSymbols || overlap >= 0.30;
            if (!related)
                continue;

            var savedNeg = HasNegation(saved.Text);
            var savedLower = saved.Text.ToLowerInvariant();
            var polarityConflict = candidateNeg != savedNeg && (overlap >= 0.25 || sharedPath || sharedSymbols);
            var choiceConflict = ContrastingPairs.Any(pair =>
                (ContainsWord(candidateLower, pair.Left) && ContainsWord(savedLower, pair.Right)) ||
                (ContainsWord(candidateLower, pair.Right) && ContainsWord(savedLower, pair.Left)));
            var pathRedefinition = sharedPath && overlap >= 0.35 && NormalizeForCompare(text) != NormalizeForCompare(saved.Text);

            if (polarityConflict || choiceConflict || pathRedefinition)
            {
                conflicts.Add(saved.Id);
                firstReason ??= $"与已有记忆「{Preview(saved.Text)}」存在冲突或口径差异";
            }
        }
        return (conflicts.ToImmutable(), firstReason);
    }

    private static IEnumerable<string> SplitStatements(string text)
    {
        var inFence = false;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence || line.Length == 0 || line.StartsWith('#') || line.StartsWith('|'))
                continue;
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                line = line[2..].Trim();
            else if (line.Length > 3 && char.IsAsciiDigit(line[0]) && line[1] == '.' && line[2] == ' ')
                line = line[3..].Trim();
            line = CleanMarkdown(line);
            if (line.Length == 0)
                continue;

            var start = 0;
            for (var i = 0; i < line.Length; i++)
            {
                var ch = line[i];
                var sentenceEnd = ch is '。' or '！' or '？' or ';' or '；' ||
                    (ch == '.' && (i + 1 == line.Length || char.IsWhiteSpace(line[i + 1])) && !LooksLikeExtension(line, i));
                if (!sentenceEnd)
                    continue;
                var piece = line[start..(i + 1)].Trim();
                if (piece.Length > 0)
                    yield return piece;
                start = i + 1;
            }
            if (start < line.Length)
            {
                var tail = line[start..].Trim();
                if (tail.Length > 0)
                    yield return tail;
            }
        }
    }

    private static bool LooksLikeExtension(string line, int dotIndex)
    {
        return dotIndex > 0 && dotIndex + 1 < line.Length &&
            char.IsLetterOrDigit(line[dotIndex - 1]) && char.IsLetterOrDigit(line[dotIndex + 1]);
    }

    private static string CleanMarkdown(string line)
    {
        var cleaned = MarkdownLinkPattern().Replace(line, "$1");
        cleaned = cleaned.Replace("**", "", StringComparison.Ordinal).Replace("__", "", StringComparison.Ordinal);
        return MultiSpacePattern().Replace(cleaned, " ").Trim();
    }

    private static ImmutableArray<string> MatchPaths(string statement, ImmutableArray<string> touchedPaths)
    {
        if (touchedPaths.IsEmpty)
            return [];
        var matched = ImmutableArray.CreateBuilder<string>();
        foreach (var path in touchedPaths)
        {
            var fileName = Path.GetFileName(path);
            if (statement.Contains(path, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(fileName) && fileName.Contains('.') && statement.Contains(fileName, StringComparison.OrdinalIgnoreCase)))
            {
                matched.Add(path);
            }
        }
        return matched.ToImmutable();
    }

    private static string TrimStatement(string statement)
    {
        statement = statement.Trim();
        if (statement.Length <= MaxCandidateChars)
            return statement;
        var end = Utf16Text.PrefixEnd(statement, MaxCandidateChars - 1);
        return statement[..end].TrimEnd() + "…";
    }

    private static bool HasCodeSymbol(string text)
    {
        return text.Contains('`') || MemorySelection.ExtractSymbols(text).Count > 0;
    }

    private static bool ContainsAny(string text, string[] cues)
    {
        return cues.Any(cue => text.Contains(cue, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasNegation(string text)
    {
        return NegationCues.Any(cue => text.Contains(cue, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ContainsWord(string lowerText, string word)
    {
        var index = lowerText.IndexOf(word, StringComparison.Ordinal);
        while (index >= 0)
        {
            var leftOk = index == 0 || !char.IsLetterOrDigit(lowerText[index - 1]);
            var end = index + word.Length;
            var rightOk = end == lowerText.Length || !char.IsLetterOrDigit(lowerText[end]);
            if (leftOk && rightOk)
                return true;
            index = lowerText.IndexOf(word, end, StringComparison.Ordinal);
        }
        return false;
    }

    private static string NormalizeForCompare(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static double Jaccard(HashSet<string> left, HashSet<string> right)
    {
        if (left.Count == 0 || right.Count == 0)
            return 0;
        var intersection = 0;
        foreach (var item in left)
        {
            if (right.Contains(item))
                intersection++;
        }
        var union = left.Count + right.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static string Preview(string text)
    {
        if (text.Length <= 28)
            return text;
        var end = Utf16Text.PrefixEnd(text, 27);
        return text[..end] + "…";
    }

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLinkPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpacePattern();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKeyPattern();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_\-]{12,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9\-]{10,}|AIza[0-9A-Za-z\-_]{20,})\b")]
    private static partial Regex KnownTokenPrefixPattern();

    [GeneratedRegex(@"\b(?:Bearer\s+[A-Za-z0-9\-._~+/]+=*|Basic\s+[A-Za-z0-9+/]{12,}={0,2}|eyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})\b")]
    private static partial Regex BearerOrJwtPattern();

    [GeneratedRegex(@"(?:api[_\-\s]?key|access[_\-\s]?token|auth[_\-\s]?token|client[_\-\s]?secret|secret[_\-\s]?key|password|passwd|pwd|accountkey|密钥|密码|口令|凭据)\s*[:=]\s*[""']?[^\s""',;]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex SecretAssignmentPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9/\\._\-])(?=[A-Za-z0-9_\-]{28,}\b)(?=.*[A-Z])(?=.*[a-z])(?=.*\d)[A-Za-z0-9_\-]{28,}(?![A-Za-z0-9/\\._\-])")]
    private static partial Regex HighEntropyTokenPattern();
}
