using System.Text;
using System.Text.Json;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models.Responses;

// An ordinary continuation appends one batch. A checkpoint summarizes its older prefix.
// A forced answer can consult original evidence even when the checkpoint omitted it.
internal sealed record EvidenceWindow(AgentStep? Checkpoint, AgentStep[] Steps, ToolExchange[] Exchanges, int Budget)
{
    internal static EvidenceWindow Select(ModelRequest request, CompactionPlan? plan, HarnessPolicy policy, int inputLimit)
    {
        var checkpoint = request.History.LastOrDefault(s => s.Compaction is not null);
        var through = checkpoint?.Compaction?.ThroughStep ?? 0;
        var end = plan?.Boundary.ThroughStep ?? request.History.Length;
        var steps = request.History.Skip(through).Take(end - through).Where(s => s.Compaction is null).ToArray();
        var batch = policy.ToolBatchTokens;
        if (plan is not null)
        {
            var older = steps.SelectMany(s => s.ModelExchanges()).Where(e => e.Result.SkillSource is null);
            return new(checkpoint, steps, [.. older], batch);
        }
        if (request.RemainingRequests > 0)
            return new(checkpoint, steps, steps.Length == 0 ? [] : [.. steps[^1].Exchanges], batch);

        var batches = 0;
        List<ToolExchange> evidence = [];
        foreach (var (index, step) in request.History.Index())
        {
            var start = evidence.Count;
            foreach (var exchange in step.ModelExchanges())
            {
                // Do not revive old skill bodies or preview parameters. The checkpoint carries
                // the commit and verification facts. Only recover source and command evidence.
                if (index < through && (exchange.Result.SkillSource is not null ||
                    !exchange.Call.IsWorkspaceEvidence && exchange.Result.Web is null && exchange.Call.Name != "read_output"))
                {
                    continue;
                }
                evidence.Add(exchange);
            }
            if (evidence.Count > start)
                batches++;
        }

        var limit = Math.Min(64 * 1024, inputLimit / 2);
        return new(checkpoint, steps, [.. evidence], (int)Math.Min(limit, (long)batches * batch));
    }

    internal readonly record struct Pair(string Text, string? Note, string? Origin)
    {
        internal IReadOnlyList<DiffRange> Diffs { get; init; } = [];
        internal ToolImage? Image { get; init; }
    }

    internal static Pair Message(ToolExchange exchange, (string Text, string? Note) output, bool compact)
    {
        var (call, result) = exchange;
        var (text, note) = output;
        var arguments = call.Arguments;
        if (call.Name == "apply_patch" && arguments != "{}" && (compact || Encoding.UTF8.GetByteCount(arguments) > 8192))
        {
            arguments = PatchSize(arguments);
            note = note is null ? "总结已省略补丁正文" : note + "，总结已省略补丁正文";
        }
        return new($"Repository evidence:\n{call.Name} {arguments}\n{result.Status} {text}", note, result.SkillSource);
    }

    // Only for detached inputs. Fit complete pairs in priority order, then restore chronology.
    // Render independently so dropping a source cannot leave a dangling reused range.
    internal IEnumerable<Pair> FitPairs(int available, HarnessPolicy policy, CancellationToken token,
        bool allowImages = false, int inputLimit = 0)
    {
        var selected = new SortedDictionary<int, Pair>();
        var remaining = available - 64;
        var bodies = Math.Min(Budget, remaining / 2);
        foreach (var (index, exchange) in Exchanges.Index().Reverse().OrderByDescending(p => ToolOutputs.Important(p.Item)))
        {
            if (remaining < 32)
                break;
            var output = new ToolOutputs([exchange], policy, Math.Min(bodies, remaining / 2), null, token);
            var pair = Message(exchange, output.Render(0, historical: true), compact: true);
            var size = InputTokenEstimate.CountText(pair.Text, remaining, token) + 16;
            if (size > remaining)
                continue;
            if (exchange.Result.Image is { } image && inputLimit > 0)
            {
                if (allowImages && size + image.EstimatedTokens <= remaining)
                {
                    var imageNote = $"图片 · {image.Width} × {image.Height} · 按像素估算";
                    pair = pair with
                    {
                        Image = image,
                        Note = pair.Note is null ? imageNote : $"{imageNote} · {pair.Note}"
                    };
                    size += image.EstimatedTokens;
                }
                else
                {
                    var degradedText = pair.Text + "\n" + ResponsesInput.OmittedImageNotice(image, inputLimit);
                    var degradedSize = InputTokenEstimate.CountText(degradedText, remaining, token) + 16;
                    // If the omission notice cannot fit, count the whole pair as missing.
                    if (degradedSize > remaining)
                        continue;
                    var omittedNote = ResponsesInput.OmittedImageNote(image);
                    pair = pair with
                    {
                        Text = degradedText,
                        Note = pair.Note is null ? omittedNote : $"{omittedNote} · {pair.Note}"
                    };
                    size = degradedSize;
                }
            }
            remaining -= size;
            bodies -= output.Spent;
            selected.Add(index, pair with { Diffs = output.Diffs });
        }
        if (selected.Count < Exchanges.Length)
        {
            var missing = Exchanges.Length - selected.Count;
            yield return new($"[Input limit: {missing} tool call/result pairs omitted. Report gaps and verify outcomes.]",
                $"输入空间不足，省略 {missing} 组工具调用与回执", null);
        }
        foreach (var pair in selected.Values)
            yield return pair;
    }

    internal static string PatchSize(string arguments)
    {
        var patch = JsonElement.Parse(arguments).GetProperty("patch").GetString()!;
        return JsonSerializer.Serialize(new { patchOmitted = true, patchBytes = Encoding.UTF8.GetByteCount(patch) });
    }
}
