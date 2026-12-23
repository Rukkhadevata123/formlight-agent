using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models.Responses;

// Scope is one visible Responses input. A rebuild starts empty. Keep offsets and references
// to immutable receipts, never a second cache of file and command output strings.
internal sealed class OutputCoverage
{
    private ImmutableDictionary<string, ToolResult> _files = [];
    private ImmutableDictionary<(Guid Id, string Field), ImmutableArray<(int Start, int End)>> _ranges = [];
    private ImmutableHashSet<Guid> _referenced = [];

    internal OutputCoverage Fork()
    {
        return new() { _files = _files, _ranges = _ranges, _referenced = _referenced };
    }

    internal bool Referenced(Guid id)
    {
        return _referenced.Contains(id);
    }

    // A later read must not reference text removed from an earlier receipt.
    internal OutputCoverage Without(HashSet<Guid> removed)
    {
        var copy = Fork();
        copy._files = _files.RemoveRange(_files.Where(p => p.Value.OutputId is { } id && removed.Contains(id)).Select(p => p.Key));
        copy._ranges = _ranges.RemoveRange(_ranges.Keys.Where(k => removed.Contains(k.Id)));
        return copy;
    }

    internal void Remember(Guid id, string field, int start, int end)
    {
        if (start >= end)
            return;
        var key = (id, field);
        var ranges = _ranges.GetValueOrDefault(key, []);
        // Adjacent pages form one visible range. Keep holes when only the head and tail were sent.
        for (var i = ranges.Length - 1; i >= 0; --i)
        {
            var (from, to) = ranges[i];
            if (to < start || from > end)
                continue;
            start = Math.Min(start, from);
            end = Math.Max(end, to);
            ranges = ranges.RemoveAt(i);
        }
        _ranges = _ranges.SetItem(key, ranges.Add((start, end)));
    }

    internal bool Covers(Guid source, string field, int start, int end)
    {
        return _ranges.TryGetValue((source, field), out var ranges) && ranges.Any(r => r.Start <= start && r.End >= end);
    }

    internal bool ReusePage(JsonObject data)
    {
        var source = data["outputId"]!.GetValue<Guid>();
        var field = data["field"]!.GetValue<string>();
        var start = data["start"]!.GetValue<int>();
        var end = data["end"]!.GetValue<int>();
        if (!Covers(source, field, start, end))
            return false;
        _referenced = _referenced.Add(source);
        data.Remove("content");
        data["reused"] = new JsonObject { ["callId"] = source, ["field"] = field, ["start"] = start, ["end"] = end };
        return true;
    }

    internal void RememberFile(JsonObject data, ToolResult result)
    {
        if (data["truncated"]?.GetValue<bool>() == false && data["path"] is JsonValue path)
            _files = _files.SetItem(path.GetValue<string>(), result);
    }

    // Only remove a prefix or suffix of complete lines. A repeated path, timestamp or
    // version hint alone does not establish that an overlapping read still matches.
    internal bool ReuseLines(JsonObject data, string value, int limit, CancellationToken token)
    {
        if (data["truncated"]?.GetValue<bool>() != false || data["path"] is not JsonValue file ||
            !_files.TryGetValue(file.GetValue<string>(), out var prior) || prior.OutputId is not { } source)
        {
            return false;
        }
        var start = data["startLine"]!.GetValue<int>();
        var end = data["endLine"]!.GetValue<int>();
        using var doc = JsonDocument.Parse(prior.Content);
        var old = doc.RootElement.GetProperty("data");
        var oldStart = old.GetProperty("startLine").GetInt32();
        var first = Math.Max(start, oldStart);
        var last = Math.Min(end, old.GetProperty("endLine").GetInt32());
        if (first > last || first > start && last < end ||
            old.GetProperty("totalLines").GetInt32() != data["totalLines"]!.GetValue<int>())
        {
            return false;
        }

        var from = Offset(value, first - start);
        var to = Offset(value, last - start + 1);
        if (to - from < 128)
            return false;
        var previous = old.GetProperty("content").GetString()!;
        var saved = previous.AsSpan(Offset(previous, first - oldStart)..Offset(previous, last - oldStart + 1));
        if (!value.AsSpan(from, to - from).SequenceEqual(saved))
            return false;

        var rest = value.Remove(from, to - from);
        if (ToolOutputs.Cost(rest, limit, token) > limit)
            return false;
        _referenced = _referenced.Add(source);
        data["reused"] = new JsonObject { ["callId"] = prior.OutputId, ["startLine"] = first, ["endLine"] = last };
        data["content"] = rest;
        if (rest.Length > 0)
            data["contentStartLine"] = from == 0 ? last + 1 : start;
        return true;
    }

    private static int Offset(string text, int lines)
    {
        var start = 0;
        for (var i = 0; i < lines; i++)
        {
            var newline = text.IndexOf('\n', start);
            if (newline == -1)
                return text.Length;
            start = newline + 1;
        }
        return start;
    }
}
