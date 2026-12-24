using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace Formlight.Agent.Core.Loop;

// A rejected batch has paired receipts but no executable operations or write identities.
internal sealed class ToolBatch
{
    private ImmutableArray<ToolExchange> Receipts { get; }
    private List<(IAgentTool Tool, ToolOperation Run)> Operations { get; }
    internal bool Rejected => Operations.Count == 0 && !Receipts.IsEmpty;

    private ToolBatch(ImmutableArray<ToolExchange> receipts, List<(IAgentTool Tool, ToolOperation Run)> operations)
    {
        Receipts = receipts;
        Operations = operations;
    }

    internal static ToolBatch Bind(ModelResponse response, ToolContext context, IReadOnlyDictionary<string, IAgentTool> tools)
    {
        var calls = response.Calls().ToArray();
        if (calls.Length == 0)
            return new([], []);
        if (calls.Any(call => !tools.ContainsKey(call.Name)))
            throw new InvalidDataException("The model requested an unknown tool.");

        List<(IAgentTool Tool, ToolOperation Run)> operations = [];
        var receipts = ImmutableArray.CreateBuilder<ToolExchange>(calls.Length);
        var skipped = new ToolResult(ToolStatus.Skipped, "Not dispatched. Turn stopped, finishing or instructions changed.");
        foreach (var call in calls)
        {
            var tool = tools[call.Name];
            try
            {
                var args = JsonElement.Parse(call.Arguments);
                if (args.ValueKind != JsonValueKind.Object)
                    throw new JsonException();
                operations.Add((tool, tool.Prepare(context, args)));
                receipts.Add(new(tool.Definition.MayWrite ? call with { OperationId = Guid.CreateVersion7() } : call, skipped));
            }
            catch (ToolArgumentException error)
            {
                var result = new ToolResult(ToolStatus.InvalidArguments,
                    $"InvalidArguments: {call.Name}.{error.Field}. {error.Message} No calls in this batch ran. Correct the arguments or summarize.")
                {
                    Observation = new ToolObservation.Invalid(call.Name, error.Field)
                };
                receipts.Add(new(call with { Arguments = "{}" }, result));
            }
            catch (JsonException)
            {
                throw new InvalidDataException($"Invalid argument object for {call.Name}. No calls were executed.");
            }
        }
        if (operations.Count == calls.Length)
            return new(receipts.MoveToImmutable(), operations);

        // Keep a receipt for every provider ID. No dispatch identity or executable prefix survives rejection.
        return new([.. receipts.Select(item => item.Result.Status == ToolStatus.InvalidArguments ? item :
            new ToolExchange(item.Call with { OperationId = null },
                new(ToolStatus.Skipped, "Not executed: another call had invalid arguments.")))], []);
    }

    private const int MaxParallelReads = 4;

    private static bool CanParallelize(IAgentTool tool)
    {
        return !tool.Definition.MayWrite && tool.Definition.ParallelReadOnly;
    }

    internal async Task<(AgentStep Step, ToolStatus? Stop)> ExecuteAsync(ModelRequest request, ModelResponse response,
        ConversationTurn? turn, TurnMeasurements measurements, Action<int, string?> progress, CancellationToken cancellationToken)
    {
        var activity = measurements.Activity;
        var step = new AgentStep(response.Text, Receipts, response.Completion!.Usage);
        ToolStatus? stop = null;
        for (var i = 0; i < Operations.Count && !cancellationToken.IsCancellationRequested;)
        {
            if (CanParallelize(Operations[i].Tool))
            {
                var end = i + 1;
                while (end < Operations.Count && end - i < MaxParallelReads && CanParallelize(Operations[end].Tool))
                    end++;
                if (end - i > 1)
                {
                    (step, stop, var dispatched) = await ExecuteParallelWaveAsync(
                        request, step, i, end, turn, measurements, progress, cancellationToken);
                    if (!dispatched || stop is not null)
                        break;
                    i = end;
                    continue;
                }
            }

            var call = step.Exchanges[i].Call;
            var (tool, run) = Operations[i];
            var mayWrite = tool.Definition.MayWrite;
            if (turn is not null)
            {
                var pending = new ToolExchange(call, new(ToolStatus.Uncertain, "Dispatch recorded without a confirmed result."));
                if (mayWrite)
                    activity.Move(RequestPhase.Saving);
                if (!turn.TryDispatch(request.History.Add(step with { Exchanges = step.Exchanges.SetItem(i, pending) }), mayWrite))
                    break;
                progress(request.Number, null);
            }
            measurements.Dispatch();
            activity.Move(RequestPhase.Executing);
            var started = Stopwatch.GetTimestamp();
            var result = await InvokeAsync(run, call, mayWrite, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                activity.Move(RequestPhase.Cancelling);
            var completed = new ToolExchange(call, result) { DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds };
            step = step with { Exchanges = step.Exchanges.SetItem(i, completed) };
            activity.Move(RequestPhase.Saving);
            turn?.Checkpoint(request.History.Add(step));
            progress(request.Number, null);
            if (result.Status is ToolStatus.Uncertain or ToolStatus.Unavailable or ToolStatus.Cancelled)
            {
                stop = result.Status;
                break;
            }
            i++;
        }
        return (step, stop);
    }

    private async Task<(AgentStep Step, ToolStatus? Stop, bool Dispatched)> ExecuteParallelWaveAsync(
        ModelRequest request, AgentStep step, int start, int end, ConversationTurn? turn,
        TurnMeasurements measurements, Action<int, string?> progress, CancellationToken cancellationToken)
    {
        var activity = measurements.Activity;
        var count = end - start;
        if (turn is not null)
        {
            var exchanges = step.Exchanges.ToBuilder();
            for (var k = start; k < end; k++)
                exchanges[k] = new(exchanges[k].Call, new(ToolStatus.Uncertain, "Dispatch recorded without a confirmed result."));
            if (!turn.TryDispatch(request.History.Add(step with { Exchanges = exchanges.MoveToImmutable() }), mayWrite: false))
                return (step, null, false);
            progress(request.Number, null);
        }

        for (var k = 0; k < count; k++)
            measurements.Dispatch();
        activity.Move(RequestPhase.Executing);

        var tasks = new Task<ToolExchange>[count];
        for (var offset = 0; offset < count; offset++)
        {
            var index = start + offset;
            var call = step.Exchanges[index].Call;
            var run = Operations[index].Run;
            tasks[offset] = ExecuteReadAsync(run, call, cancellationToken);
        }

        var results = await Task.WhenAll(tasks);
        if (cancellationToken.IsCancellationRequested)
            activity.Move(RequestPhase.Cancelling);

        ToolStatus? stop = null;
        var updated = step.Exchanges.ToBuilder();
        for (var offset = 0; offset < count; offset++)
        {
            var exchange = results[offset];
            updated[start + offset] = exchange;
            if (stop is null && exchange.Result.Status is ToolStatus.Uncertain or ToolStatus.Unavailable or ToolStatus.Cancelled)
                stop = exchange.Result.Status;
        }
        step = step with { Exchanges = updated.MoveToImmutable() };
        activity.Move(RequestPhase.Saving);
        turn?.Checkpoint(request.History.Add(step));
        progress(request.Number, null);
        return (step, stop, true);
    }

    private static async Task<ToolExchange> ExecuteReadAsync(ToolOperation run, ToolCall call, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await InvokeAsync(run, call, mayWrite: false, cancellationToken);
        return new(call, result) { DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds };
    }

    private static async Task<ToolResult> InvokeAsync(ToolOperation run, ToolCall call, bool mayWrite, CancellationToken token)
    {
        try
        {
            return await run(call, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return mayWrite
                ? new(ToolStatus.Uncertain, "Cancelled without a confirmed write result. Check the workspace before continuing.")
                : new(ToolStatus.Cancelled, "Tool cancelled.");
        }
        catch (IOException error)
        {
            return mayWrite ? new(ToolStatus.Uncertain, "No confirmed execution result.") : new(ToolStatus.Failed, error.Message);
        }
    }
}
