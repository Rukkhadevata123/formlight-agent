using System.Collections.Immutable;
using System.Text.Json;

namespace Formlight.Agent.Core;

/// <summary>Runs sequential tool batches for a single user turn with a bounded model request count.</summary>
public sealed class AgentLoop
{
    private readonly IModelClient _model;
    private readonly Dictionary<string, IAgentTool> _tools;
    private readonly ImmutableArray<ToolDefinition> _definitions;
    private readonly int _maxRequests;

    /// <summary>Registers a fixed set of uniquely named tools for this loop.</summary>
    public AgentLoop(IModelClient model, IEnumerable<IAgentTool> tools, int maxRequests = 8)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRequests);
        _model = model;
        _tools = tools.ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);
        _definitions = [.. _tools.Values.Select(tool => tool.Definition)];
        _maxRequests = maxRequests;
    }

    /// <summary>Starts with an empty history and returns the turn's accepted steps and terminal status.</summary>
    public async Task<TurnResult> RunAsync(string prompt, CancellationToken cancellationToken = default)
    {
        var history = ImmutableArray<AgentStep>.Empty;
        ModelContinuation? continuation = null;
        for (var number = 1; number <= _maxRequests; number++)
        {
            var request = new ModelRequest(number, prompt, _definitions, history, _maxRequests - number, continuation);
            var response = new ModelResponse();
            List<(ToolCall Call, ToolOperation Run)> batch;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await foreach (var update in _model.StreamAsync(request, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    response.Append(update);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (response.Completion is null)
                    return new(TurnStatus.Interrupted, number, history, "Stream ended without response completion.");

                // No operation is invoked until the entire batch has been bound.
                batch = PrepareBatch(response);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(TurnStatus.Cancelled, number, history);
            }
            catch (InvalidDataException error)
            {
                return new(TurnStatus.InvalidResponse, number, history, error.Message);
            }
            catch (IOException error)
            {
                return new(TurnStatus.Interrupted, number, history, error.Message);
            }

            var results = ImmutableArray.CreateBuilder<ToolExchange>(batch.Count);
            ToolStatus? stop = null;
            foreach (var (call, run) in batch)
            {
                var result = stop.HasValue || cancellationToken.IsCancellationRequested
                    ? new ToolResult(ToolStatus.Skipped, "Turn stopped before dispatch.")
                    : await InvokeAsync(run, cancellationToken);
                results.Add(new ToolExchange(call, result));
                if (result.Status is ToolStatus.Uncertain or ToolStatus.Unavailable or ToolStatus.Cancelled)
                    stop = result.Status;
            }

            continuation = response.Completion.Continuation;
            history = history.Add(new AgentStep(response.Text, results.MoveToImmutable(), response.Completion.Usage));
            if (stop is ToolStatus.Uncertain or ToolStatus.Unavailable)
                return new(TurnStatus.Interrupted, number, history, $"Tool execution stopped ({stop}).");
            if (stop == ToolStatus.Cancelled || cancellationToken.IsCancellationRequested)
                return new(TurnStatus.Cancelled, number, history);
            if (batch.Count == 0)
                return new(TurnStatus.Completed, number, history);
        }

        return new(TurnStatus.RequestLimit, _maxRequests, history, "Model request limit reached.");
    }

    private List<(ToolCall Call, ToolOperation Run)> PrepareBatch(ModelResponse response)
    {
        List<(ToolCall, ToolOperation)> batch = [];
        foreach (var call in response.Calls())
        {
            if (!_tools.TryGetValue(call.Name, out var tool))
                throw new InvalidDataException($"Unknown tool '{call.Name}' in call '{call.Id}'.");

            try
            {
                var args = JsonElement.Parse(call.Arguments);
                if (args.ValueKind != JsonValueKind.Object)
                    throw new JsonException("Expected a JSON object.");
                batch.Add((call, tool.Prepare(args)));
            }
            catch (JsonException error)
            {
                throw new InvalidDataException($"Invalid arguments for '{call.Id}' ({call.Name}): {error.Message}", error);
            }
        }
        return batch;
    }

    private static async Task<ToolResult> InvokeAsync(ToolOperation run, CancellationToken token)
    {
        try
        {
            return await run(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(ToolStatus.Cancelled, "Tool cancelled.");
        }
        catch (IOException error)
        {
            return new(ToolStatus.Failed, error.Message);
        }
    }
}
