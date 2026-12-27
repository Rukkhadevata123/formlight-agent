using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Formlight.Agent.Core;

/// <summary>One saved tool invocation normalized for search, quoting and export.</summary>
public sealed record SavedToolReceipt(
    int Index,
    string CallId,
    string ToolName,
    ToolStatus Status,
    string? Summary,
    string Text,
    bool Truncated,
    ImmutableArray<string> Paths,
    long? DurationMs = null,
    ImmutableArray<WebSource> WebSources = default)
{
    /// <summary>Whether this saved receipt has non-empty, confirmed text eligible for quoting.</summary>
    public bool CanQuote => Status is not (ToolStatus.Uncertain or ToolStatus.Skipped) && !string.IsNullOrWhiteSpace(Text);
}

/// <summary>Canonical UTF-16 text extraction for saved tool receipts and referenced file paths.</summary>
public static class ToolReceiptText
{
    private static readonly string[] PatchPathPrefixes =
    [
        "*** Update File: ",
        "*** Add File: ",
        "*** Delete File: ",
        "*** Move to: "
    ];

    /// <summary>Normalize CR and CRLF line endings to LF.</summary>
    public static string NormalizeNewlines(string text)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    /// <summary>Verify that a string contains no unpaired UTF-16 surrogate code units.</summary>
    public static bool IsWellFormedUtf16(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return false;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Extract every saved tool receipt in chronological order across all steps of a turn.</summary>
    public static ImmutableArray<SavedToolReceipt> EnumerateReceipts(TurnRecord turn)
    {
        var receipts = ImmutableArray.CreateBuilder<SavedToolReceipt>();
        var ordinal = 0;
        foreach (var step in turn.Result.Steps)
        {
            foreach (var exchange in step.Exchanges)
            {
                receipts.Add(ExtractReceipt(exchange, ordinal));
                ordinal++;
            }
        }
        return receipts.ToImmutable();
    }

    /// <summary>Extract distinct user-visible file paths recorded on a turn outside tool result bodies.</summary>
    public static ImmutableArray<string> ExtractTurnPaths(TurnRecord turn)
    {
        List<string> paths = [];
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        void Add(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            var trimmed = value.Trim();
            if (seen.Add(trimmed))
                paths.Add(trimmed);
        }

        foreach (var label in turn.AttachmentLabels)
            Add(label);
        if (turn.Review is { } review)
        {
            foreach (var file in review.Included)
                Add(file);
            foreach (var gap in review.Omitted)
                Add(gap);
        }
        if (turn.Result.Changes is { } changes)
        {
            foreach (var file in changes.Files)
            {
                Add(file.Path);
                Add(file.Previous);
            }
        }
        return [.. paths];
    }

    /// <summary>Extract a human-readable, LF-normalized view of one saved tool exchange.</summary>
    public static SavedToolReceipt ExtractReceipt(ToolExchange exchange, int index)
    {
        var call = exchange.Call;
        var result = exchange.Result;
        List<string> paths = [];
        HashSet<string> seenPaths = [with(StringComparer.Ordinal)];

        void AddPath(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;
            var trimmed = value.Trim();
            if (seenPaths.Add(trimmed))
                paths.Add(trimmed);
        }

        if (!string.IsNullOrWhiteSpace(result.SkillSource))
            AddPath(result.SkillSource);

        var summary = ExtractCallSummary(call, result, AddPath);
        if (result.Status is ToolStatus.Uncertain or ToolStatus.Skipped)
        {
            return new(index, call.Id, call.Name, result.Status, summary, "", false, [.. paths],
                exchange.DurationMs, result.Web?.Sources ?? []);
        }

        var (text, truncated) = ExtractResultBody(result, AddPath);
        return new(index, call.Id, call.Name, result.Status, summary, NormalizeNewlines(text), truncated,
            [.. paths], exchange.DurationMs, result.Web?.Sources ?? []);
    }

    private static string? ExtractCallSummary(ToolCall call, ToolResult result, Action<string?> addPath)
    {
        if (result.Status == ToolStatus.InvalidArguments)
            return null;
        if (string.IsNullOrWhiteSpace(call.Arguments) || !call.Arguments.AsSpan().TrimStart().StartsWith('{'))
            return string.IsNullOrWhiteSpace(call.Arguments) ? null : Utf16Text.Shorten(NormalizeNewlines(call.Arguments), 240);

        try
        {
            using var doc = JsonDocument.Parse(call.Arguments);
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return null;

            switch (call.Name)
            {
                case "read_file":
                case "read_image":
                    var readPath = GetString(args, "path");
                    addPath(readPath);
                    return readPath;
                case "find_files":
                case "search_text":
                    var directory = GetString(args, "directory");
                    var glob = GetString(args, "glob");
                    var name = GetString(args, "name");
                    var query = GetString(args, "query");
                    addPath(directory);
                    addPath(glob);
                    addPath(name);
                    var parts = new[] { query, directory, glob, name }.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
                    return parts.Length == 0 ? null : Utf16Text.Shorten(string.Join(" · ", parts), 240);
                case "bash":
                case "start_job":
                    return GetString(args, "command") is { } command ? Utf16Text.Shorten(NormalizeNewlines(command), 240) : null;
                case "apply_patch":
                    if (GetString(args, "patch") is { } patch)
                    {
                        ExtractPatchPaths(patch, addPath);
                        return Utf16Text.Shorten(NormalizeNewlines(patch), 240);
                    }
                    return null;
                case "commit_patch":
                    return GetString(args, "preview_id") is { } preview ? $"preview_id {preview}" : null;
                case "web_search":
                    return GetString(args, "query");
                case "web_fetch":
                    return GetString(args, "url");
                case "read_skill":
                    return result.SkillSource ?? GetString(args, "name");
                case "read_output":
                    var field = GetString(args, "field");
                    return args.TryGetProperty("offset", out var offset) ? $"{field ?? "output"} @{offset}" : field;
                default:
                    return Utf16Text.Shorten(NormalizeNewlines(call.Arguments), 240);
            }
        }
        catch (JsonException)
        {
            return Utf16Text.Shorten(NormalizeNewlines(call.Arguments), 240);
        }
    }

    private static (string Text, bool Truncated) ExtractResultBody(ToolResult result, Action<string?> addPath)
    {
        if (result.Status == ToolStatus.InvalidArguments || !result.Content.AsSpan().TrimStart().StartsWith('{'))
            return (result.Content, false);

        try
        {
            using var doc = JsonDocument.Parse(result.Content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return (result.Content, false);

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                var error = GetString(root, "error");
                return (error ?? result.Content, false);
            }

            addPath(GetString(data, "path"));
            if (data.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
            {
                foreach (var change in changes.EnumerateArray())
                {
                    if (change.ValueKind != JsonValueKind.Object ||
                        !change.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    addPath(GetString(summary, "path"));
                    addPath(GetString(summary, "moveTo"));
                }
            }

            var truncated = GetBool(data, "truncated") || GetBool(data, "outputTruncated") ||
                GetBool(data, "captureIncomplete") || GetBool(data, "sourceTruncated");

            if (data.TryGetProperty("stdout", out _) || data.TryGetProperty("stderr", out _))
            {
                var builder = new StringBuilder();
                if (GetString(data, "jobId") is { } jobId)
                {
                    var phase = GetString(data, "phase");
                    builder.Append(phase is null ? jobId : $"{jobId} · {phase}").Append('\n');
                }
                var stdout = GetString(data, "stdout") ?? "";
                var stderr = GetString(data, "stderr") ?? "";
                if (stdout.Length > 0)
                    builder.Append(stdout);
                if (stderr.Length > 0)
                {
                    if (stdout.Length > 0)
                        builder.Append(stdout.EndsWith('\n') ? "stderr:\n" : "\nstderr:\n");
                    builder.Append(stderr);
                }
                return (builder.ToString(), truncated);
            }

            if (GetString(data, "content") is { } content)
                return (content, truncated);
            if (GetString(data, "diff") is { } diff)
                return (diff, truncated);
            if (GetString(data, "mediaType") is { } mediaType &&
                data.TryGetProperty("width", out var width) && width.ValueKind == JsonValueKind.Number &&
                data.TryGetProperty("height", out var height) && height.ValueKind == JsonValueKind.Number &&
                data.TryGetProperty("byteCount", out var byteCount) && byteCount.ValueKind == JsonValueKind.Number)
            {
                var path = GetString(data, "path") ?? "image";
                var kib = (byteCount.GetInt64() + 1023) / 1024;
                var sha = GetString(data, "sha256");
                var summaryText = $"{path} · {mediaType} · {width.GetInt32()} × {height.GetInt32()} · {kib} KiB";
                return (sha is null ? summaryText : $"{summaryText}\nSHA-256: {sha}", truncated);
            }
            if (GetString(root, "error") is { } rootError)
                return (rootError, truncated);
            return (result.Content, truncated);
        }
        catch (JsonException)
        {
            return (result.Content, false);
        }
    }

    private static void ExtractPatchPaths(string patch, Action<string?> addPath)
    {
        foreach (var rawLine in patch.AsSpan().EnumerateLines())
        {
            foreach (var prefix in PatchPathPrefixes)
            {
                if (rawLine.StartsWith(prefix, StringComparison.Ordinal))
                {
                    addPath(rawLine[prefix.Length..].ToString());
                    break;
                }
            }
        }
    }

    private static string? GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
    }

    private static bool GetBool(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
    }
}
