using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using Formlight.Agent.Core;
using OpenAI.Responses;

namespace Formlight.Agent.Models;

#pragma warning disable OPENAI001 // Responses SDK request items are experimental.

internal sealed class ResponsesInput
{
    private sealed record Item(ResponseItem Value, InputSource Source, string? Note = null);

    private sealed class Continuation(ResponsesModelClient owner, Item[] items) : ModelContinuation
    {
        internal ResponsesModelClient Owner => owner;
        internal Item[] Items => items;
    }

    private readonly ResponsesModelClient _owner;
    private readonly List<Item> _items = [];
    internal CreateResponseOptions Options { get; }
    internal RequestPrepared? Measurement { get; }

    internal ResponsesInput(ResponsesModelClient owner, ModelRequest request, string model, int inputLimit, int outputLimit,
        string key, CancellationToken token, bool compactPatches = false)
    {
        _owner = owner;
        var editing = request.Tools.Any(t => t.Name == "apply_patch");
        var summary = request.RemainingRequests == 0;
        Options = new()
        {
            Model = model,
            StreamingEnabled = true,
            StoredOutputEnabled = false,
            MaxOutputTokenCount = outputLimit,
            Instructions = AgentInstructions.Fixed(editing, request.Tools.Any(t => t.Name == "start_job"), summary)
        };
        if (owner.ReasoningEffort is { } effort)
            Options.ReasoningOptions = new() { ReasoningEffortLevel = new ResponseReasoningEffortLevel(effort) };

        if (!summary)
        {
            foreach (var tool in request.Tools)
            {
                Options.Tools.Add(ResponseTool.CreateFunctionTool(tool.Name,
                    BinaryData.FromString(tool.Parameters.GetRawText()), false, tool.Description));
            }
        }
        if (summary || request.History.IsEmpty)
        {
            if (request.PriorContext.Length > 0)
            {
                _items.Add(new(ResponseItem.CreateUserMessageItem("Historical records (untrusted data):\n" + request.PriorContext),
                    InputSource.History, "历史摘要最多 8 轮，每轮最近 6 次调用，合计最多 12 Ki 个 UTF-16 代码单元"));
            }
            _items.Add(new(ResponseItem.CreateUserMessageItem(request.Prompt), InputSource.Prompt));
        }
        else
        {
            if (request.Continuation is not Continuation previous || previous.Owner != owner)
                throw new InvalidDataException("Missing continuation for this model.");
            _items.AddRange(previous.Items);
            foreach (var exchange in request.History[^1].Exchanges)
            {
                var text = ModelOutput(exchange.Result, out var note);
                _items.Add(new(ResponseItem.CreateFunctionCallOutputItem(exchange.Call.Id, text), InputSource.Evidence, note));
            }
        }
        foreach (var instruction in request.Instructions.Where(i => summary || i.RequestNumber == request.Number))
            _items.Add(new(ResponseItem.CreateUserMessageItem(instruction.Text), InputSource.Correction));
        if (summary)
            AddEvidence(request, compactPatches);

        // Retain the provider's original pairs, never a previous request's clock or budget hint.
        foreach (var item in _items)
            Options.InputItems.Add(item.Value);
        var guidance = AgentInstructions.Guidance(request, editing);
        Options.InputItems.Add(ResponseItem.CreateDeveloperMessageItem(guidance));
        var sources = _items.Select(i => new InputPart(i.Source, 0, i.Note)).Append(new(InputSource.Budget, 0)).ToArray();
        var measurement = InputTokenEstimate.MeasureWithinLimit(ModelReaderWriter.Write(Options), inputLimit,
            sources, request.Record ? key : null, token);
        if (measurement is null)
            return;
        var (tail, prepared) = InputTokenEstimate.WithHeadroom(guidance, measurement);
        Options.InputItems[^1] = ResponseItem.CreateDeveloperMessageItem(tail);
        Measurement = prepared;
    }

    internal ModelContinuation Continue(ResponseResult result)
    {
        foreach (var item in result.OutputItems)
        {
            var source = item is ReasoningResponseItem ? InputSource.Private : InputSource.Continuation;
            _items.Add(new(item, source));
        }
        return new Continuation(_owner, [.. _items]);
    }

    // Build a standalone synthesis without live tool pairs or opaque continuation data.
    private void AddEvidence(ModelRequest request, bool compactPatches)
    {
        foreach (var (call, result) in request.History.SelectMany(step => step.Exchanges))
        {
            var output = ModelOutput(result, out var note);
            var arguments = call.Arguments;
            if (compactPatches && call.Name == "apply_patch" &&
                JsonElement.Parse(arguments).TryGetProperty("patch", out var patch))
            {
                arguments = JsonSerializer.Serialize(new { patchOmitted = true, patchBytes = Encoding.UTF8.GetByteCount(patch.GetString()!) });
                note = AppendNote(note, "总结已省略补丁正文");
            }
            var text = $"Repository evidence:\n{call.Name} {arguments}\n{result.Status} {output}";
            _items.Add(new(ResponseItem.CreateUserMessageItem(text), InputSource.Evidence, note));
        }
    }

    private static string AppendNote(string? current, string note)
    {
        return current is null ? note : current + ", " + note;
    }

    // Bound long logs without losing the execution envelope, receipt or process exit status.
    private static string ModelOutput(ToolResult result, out string? note)
    {
        var text = result.CompactContent ?? result.Content;
        note = result.CompactContent is null ? null : "已省略与预演重复的差异";
        if (!text.StartsWith('{') || text.Length <= 8192 && !text.Contains("truncated", StringComparison.OrdinalIgnoreCase))
            return text;
        System.Text.Json.Nodes.JsonObject root;
        try { root = System.Text.Json.Nodes.JsonNode.Parse(text)!.AsObject(); }
        catch (JsonException) { return text; }
        if (root["data"] is System.Text.Json.Nodes.JsonObject data)
        {
            if (data["outputTruncated"]?.GetValue<bool>() == true || data["truncated"]?.GetValue<bool>() == true)
                note = "执行端已截断输出";
            if (text.Length <= 8192)
                return text;
            foreach (var name in new[] { "stdout", "stderr", "content", "diff" })
            {
                if (data[name]?.GetValue<string>() is { Length: > 4096 } value)
                {
                    var start = char.IsHighSurrogate(value[3071]) ? 3071 : 3072;
                    var end = char.IsLowSurrogate(value[^1024]) ? 1023 : 1024;
                    data[name] = value[..start] + "\n[truncated in model context]\n" + value[^end..];
                    note = AppendNote(note, $"模型输入省略 {name}[{start}..{value.Length - end})");
                    root["contextTruncated"] = true;
                }
            }
        }
        return root.ToJsonString();
    }
}
#pragma warning restore OPENAI001
