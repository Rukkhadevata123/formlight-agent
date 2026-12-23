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
        string key, CancellationToken token, bool reduced = false)
    {
        _owner = owner;
        var editing = request.Tools.Any(t => t.Name == "apply_patch");
        var summary = request.RemainingRequests == 0;
        ToolExchange[] exchanges = summary ? [.. request.History.SelectMany(s => s.Exchanges)]
            : request.History.IsEmpty ? [] : [.. request.History[^1].Exchanges];
        var outputs = new ToolOutputs(exchanges, Math.Min(12_288, inputLimit / 3) / (reduced ? 4 : 1), token);
        Options = new()
        {
            Model = model,
            StreamingEnabled = true,
            StoredOutputEnabled = false,
            MaxOutputTokenCount = outputLimit,
            Instructions = AgentInstructions.Fixed(editing, request.Tools.Any(t => t.Name == "start_job"), summary,
                request.Tools.Any(t => t.Name == "read_output"))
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
            foreach (var exchange in exchanges)
            {
                var (text, note) = outputs.Render(exchange);
                _items.Add(new(ResponseItem.CreateFunctionCallOutputItem(exchange.Call.Id, text), InputSource.Evidence, note));
            }
        }
        foreach (var instruction in request.Instructions.Where(i => summary || i.RequestNumber == request.Number))
            _items.Add(new(ResponseItem.CreateUserMessageItem(instruction.Text), InputSource.Correction));
        if (summary)
            AddEvidence(exchanges, outputs, reduced);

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
        Measurement = prepared with { Diffs = [.. outputs.Diffs] };
    }

    internal ModelContinuation Continue(ResponseResult result)
    {
        foreach (var item in result.OutputItems)
        {
            var source = item is ReasoningResponseItem ? InputSource.Private : InputSource.Continuation;
            // The SDK has already verified the original call and the loop has its exact arguments.
            // Keep item identity, opaque state and pairing intact when eliding a large patch on continuation.
            string? note = null;
            if (item is FunctionCallResponseItem { FunctionName: "apply_patch" } call &&
                call.FunctionArguments.ToMemory().Length > 8192)
            {
                call.FunctionArguments = BinaryData.FromString(PatchSize(call.FunctionArguments.ToString()));
                note = "续接已省略补丁正文";
            }
            _items.Add(new(item, source, note));
        }
        return new Continuation(_owner, [.. _items]);
    }

    // Build a standalone synthesis without live tool pairs or opaque continuation data.
    private void AddEvidence(ToolExchange[] exchanges, ToolOutputs outputs, bool reduced)
    {
        foreach (var exchange in exchanges)
        {
            var (call, result) = exchange;
            var (output, note) = outputs.Render(exchange);
            var arguments = call.Arguments;
            if (call.Name == "apply_patch" && (reduced || Encoding.UTF8.GetByteCount(arguments) > 8192))
            {
                arguments = PatchSize(arguments);
                note = note is null ? "总结已省略补丁正文" : note + "，总结已省略补丁正文";
            }
            var text = $"Repository evidence:\n{call.Name} {arguments}\n{result.Status} {output}";
            _items.Add(new(ResponseItem.CreateUserMessageItem(text), InputSource.Evidence, note));
        }
    }

    private static string PatchSize(string arguments)
    {
        var patch = JsonElement.Parse(arguments).GetProperty("patch").GetString()!;
        return JsonSerializer.Serialize(new { patchOmitted = true, patchBytes = Encoding.UTF8.GetByteCount(patch) });
    }
}
#pragma warning restore OPENAI001
