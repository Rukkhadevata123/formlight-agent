using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;

namespace Formlight.Agent.Core;

/// <summary>Runs sequential tool batches for a single user turn with a bounded model request count.</summary>
public sealed class AgentLoop
{
    private readonly IModelClient _model;
    private readonly Dictionary<string, IAgentTool> _tools;
    private readonly ImmutableArray<ToolDefinition> _definitions;
    private readonly int _maxRequests;
    private readonly TimeLimits _limits;
    private readonly TimeProvider _clock;
    private readonly bool _record;

    /// <summary>Guidance selected before the first request. Never imported from conversation history.</summary>
    public ImmutableArray<GuidanceItem> Guidance { get; init; } = [];

    /// <summary>Request one tool-free answer without taking a conversation lease.</summary>
    public bool Aside { get; init; }

    /// <summary>Validated at admission and discarded with this loop.</summary>
    public ImmutableArray<TurnAttachment> Attachments { get; init; } = [];

    /// <summary>Observe the active request. A null fragment signals a new checkpoint, replacing temporary text.</summary>
    public event Action<int, string?>? Progress;

    /// <summary>Registers a fixed set of uniquely named tools for this loop.</summary>
    public AgentLoop(IModelClient model, IEnumerable<IAgentTool> tools, int maxRequests = 8,
        TimeLimits? limits = null, TimeProvider? clock = null, bool record = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRequests);
        _model = model;
        _tools = tools.ToDictionary(tool => tool.Definition.Name, StringComparer.Ordinal);
        _definitions = [.. _tools.Values.Select(tool => tool.Definition)];
        _maxRequests = maxRequests;
        _limits = limits ?? new();
        _limits.Validate();
        _clock = clock ?? TimeProvider.System;
        _record = record;
    }

    /// <summary>Starts with an empty history and returns the turn's accepted steps and terminal status.</summary>
    public async Task<TurnResult> RunAsync(string prompt, CancellationToken cancellationToken = default)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_limits.TurnSeconds), _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var result = await RunLoopAsync(prompt, null, linked.Token);
        return result.Status != TurnStatus.Cancelled ? result : WithReason(result, cancellationToken.IsCancellationRequested
            ? StopReason.User : deadline.IsCancellationRequested ? StopReason.TurnTimeout : StopReason.UnknownCancellation);
    }

    /// <summary>Run a reserved turn with durable dispatch checkpoints and turn-scoped steering.</summary>
    public async Task<TurnResult> RunAsync(ConversationTurn turn, CancellationToken cancellationToken = default,
        StopReason cancellationReason = StopReason.User)
    {
        var token = turn.Start();
        TurnResult? result = null;
        try
        {
            var snapshot = turn.Snapshot;
            using var registration = cancellationToken.Register(() => turn.Cancel(snapshot.TurnId, cancellationReason));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_limits.TurnSeconds), _clock);
            using var timeout = deadline.Token.Register(() => turn.Cancel(snapshot.TurnId, StopReason.TurnTimeout));
            result = await RunLoopAsync(snapshot.Prompt, turn, token);
            if (result.Status == TurnStatus.Cancelled ||
                result is { Status: TurnStatus.Interrupted, StopReason: null } && turn.Cancellation.HasValue)
            {
                result = WithReason(result, turn.Cancellation ?? StopReason.UnknownCancellation);
            }
            return result;
        }
        finally
        {
            turn.Finish(result);
        }
    }

    private TurnResult WithReason(TurnResult result, StopReason reason)
    {
        return result with
        {
            StopReason = reason,
            TimeoutSeconds = reason switch
            {
                StopReason.TurnTimeout => _limits.TurnSeconds,
                StopReason.RequestTimeout => _limits.RequestSeconds,
                StopReason.StreamIdle => _limits.IdleSeconds,
                _ => null
            }
        };
    }

    private async Task<TurnResult> RunLoopAsync(string prompt, ConversationTurn? turn, CancellationToken cancellationToken)
    {
        var measurements = new TurnMeasurements(_maxRequests, turn, _record);
        var progress = new TurnProgress((turn?.Policy ?? HarnessPolicy.Default).RepeatLimit);
        var result = await RunRequestsAsync(prompt, turn, measurements, progress, cancellationToken);
        return measurements.Finish(result with { Evidence = progress.Evidence });
    }

    private async Task<TurnResult> RunRequestsAsync(string prompt, ConversationTurn? turn, TurnMeasurements measurements,
        TurnProgress progress, CancellationToken cancellationToken)
    {
        var turnStarted = _clock.GetTimestamp();
        var history = ImmutableArray<AgentStep>.Empty;
        var turnId = turn?.Snapshot.TurnId ?? Guid.NewGuid();
        var manual = !Aside && ContextCheckpoint.Focus(prompt) is not null;
        ModelContinuation? continuation = null;
        for (var number = 1; number <= _maxRequests; number++)
        {
            // A correction that wins the seal gets a fresh chance to change strategy.
            var evidence = progress.Evidence;
            var instructions = turn?.Request(number, history, manual || number == _maxRequests, evidence.Stalled) ?? [];
            if (instructions.LastOrDefault()?.RequestNumber == number)
            {
                progress.ResetRepetition();
                evidence = progress.Evidence;
            }
            var remaining = evidence.Stalled ? 0 : _maxRequests - number;
            var request = new ModelRequest(number, prompt, _definitions, history, remaining, continuation)
            {
                Aside = Aside,
                Context = turn?.Context ?? ConversationContext.Empty,
                Policy = turn?.Policy ?? HarnessPolicy.Default,
                Guidance = Guidance,
                Attachments = Attachments,
                Instructions = instructions,
                Record = _record,
                RemainingSeconds = Math.Max(0, _limits.TurnSeconds - (int)_clock.GetElapsedTime(turnStarted).TotalSeconds),
                Evidence = evidence
            };
            measurements.StartRequest();
            Progress?.Invoke(number, null);
            var response = new ModelResponse();
            ContextCheckpoint? compaction = null;
            List<(ToolCall Call, ToolOperation Run)> batch;
            var deadline = new ModelDeadline(_limits, _clock, cancellationToken);
            void CheckCancellation()
            {
                // CancelAsync marks the turn immediately but propagates to the model token asynchronously.
                cancellationToken.ThrowIfCancellationRequested();
                deadline.Token.ThrowIfCancellationRequested();
            }

            try
            {
                CheckCancellation();
                await foreach (var update in _model.StreamAsync(request, deadline.Token))
                {
                    if (update is not ResponseIncomplete { Reason: "content_filter" })
                        CheckCancellation();
                    deadline.Observe(update);
                    if (update is ReasoningProgress)
                        continue;
                    measurements.Observe(update);
                    if (update is RequestPrepared prepared)
                    {
                        compaction = prepared.Compaction;
                        Progress?.Invoke(number, null);
                        continue;
                    }
                    if (update is ResponseIncomplete incomplete && response.Completion is null)
                    {
                        var message = incomplete.Reason switch
                        {
                            "max_output_tokens" => $"Output limit reached (max_output_tokens={incomplete.MaxOutputTokens}).",
                            "content_filter" => "Generation stopped by the provider (content_filter).",
                            _ => "The provider stopped generation without a known reason."
                        };
                        var draft = compaction is not null || incomplete.Reason == "content_filter" ? "" : response.Text;
                        return new(TurnStatus.Interrupted, number, history, message,
                            new PartialAnswer(draft, incomplete.Reason, incomplete.Usage, incomplete.MaxOutputTokens));
                    }
                    response.Append(update);
                    if (update is TextDelta text && compaction is null)
                        Progress?.Invoke(number, text.Text);
                }

                CheckCancellation();
                if (response.Completion is null)
                {
                    return new TurnResult(TurnStatus.Interrupted, number, history, "Stream ended without response completion.",
                        compaction is null ? new PartialAnswer(response.Text) : null)
                    { StopReason = StopReason.TransportFailure };
                }

                // No operation is invoked until the entire batch has been bound.
                if (compaction is not null || manual)
                {
                    if (compaction is null || response.Calls().Any() || string.IsNullOrWhiteSpace(response.Text))
                        throw new InvalidDataException("Expected a complete text-only context summary.");
                    var summary = new AgentStep(response.Text, [], response.Completion.Usage) { Compaction = compaction };
                    var compacted = history.Add(summary);
                    if (turn is not null && !turn.TryCompact(compacted))
                        return new(TurnStatus.Cancelled, number, history);
                    history = compacted;
                    measurements.ObserveResults(summary);
                    if (manual)
                        return new(TurnStatus.Completed, number, history);
                    // The next request keeps the most recent complete provider batch. Summary output is plain data.
                    continue;
                }
                if (evidence.Stalled && response.Calls().Any())
                    throw new InvalidDataException("Tool requested after repeated batches without progress.");
                batch = PrepareBatch(response, new(turnId, history));
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException or IOException)
            {
                var text = compaction is null ? response.Text : "";
                var partial = text.Length == 0 ? null : new PartialAnswer(text, Usage: response.Completion?.Usage);
                if (deadline.Reason is { } expired)
                    return WithReason(new(TurnStatus.Interrupted, number, history, Partial: partial), expired);
                if (cancellationToken.IsCancellationRequested)
                    return new(TurnStatus.Cancelled, number, history, Partial: partial);
                var reason = error switch
                {
                    OperationCanceledException => StopReason.UnknownCancellation,
                    TimeoutException => StopReason.TransportTimeout,
                    _ => StopReason.TransportFailure
                };
                return WithReason(new(TurnStatus.Interrupted, number, history,
                    error is OperationCanceledException ? null : error.Message, partial), reason);
            }
            catch (InvalidDataException error)
            {
                return new(TurnStatus.InvalidResponse, number, history, error.Message);
            }
            finally { deadline.Dispose(); }

            var exchanges = batch.Select(item => new ToolExchange(item.Call,
                new(ToolStatus.Skipped, "Not dispatched. Turn stopped or instructions changed."))).ToImmutableArray();
            var step = new AgentStep(response.Text, exchanges, response.Completion.Usage);
            ToolStatus? stop = null;
            for (var i = 0; i < batch.Count && !cancellationToken.IsCancellationRequested; i++)
            {
                var (call, run) = batch[i];
                if (turn is not null)
                {
                    var pending = new ToolExchange(call, new(ToolStatus.Uncertain, "Dispatch recorded without a confirmed result."));
                    if (!turn.TryDispatch(history.Add(step with { Exchanges = step.Exchanges.SetItem(i, pending) })))
                        break;
                    Progress?.Invoke(number, null);
                }
                var started = Stopwatch.GetTimestamp();
                var result = await InvokeAsync(run, call, _tools[call.Name].Definition.MayWrite, cancellationToken);
                var completed = new ToolExchange(call, result) { DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds };
                step = step with { Exchanges = step.Exchanges.SetItem(i, completed) };
                turn?.Checkpoint(history.Add(step));
                Progress?.Invoke(number, null);
                if (result.Status is ToolStatus.Uncertain or ToolStatus.Unavailable or ToolStatus.Cancelled)
                {
                    stop = result.Status;
                    break;
                }
            }

            continuation = response.Completion.Continuation;
            history = history.Add(step);
            measurements.ObserveResults(step);
            progress.Observe(step.Exchanges);
            if (stop is ToolStatus.Uncertain or ToolStatus.Unavailable)
                return new(TurnStatus.Interrupted, number, history, $"Tool execution stopped ({stop}).");
            if (stop == ToolStatus.Cancelled || cancellationToken.IsCancellationRequested)
                return new(TurnStatus.Cancelled, number, history);
            if (batch.Count == 0 && (turn is null || turn.TrySeal()))
                return new(TurnStatus.Completed, number, history);
        }

        return new(TurnStatus.RequestLimit, _maxRequests, history, "Model request limit reached.");
    }

    private List<(ToolCall Call, ToolOperation Run)> PrepareBatch(ModelResponse response, ToolContext context)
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
                var operation = tool.Definition.MayWrite ? call with { OperationId = Guid.CreateVersion7() } : call;
                batch.Add((operation, tool.Prepare(context, args)));
            }
            catch (JsonException error)
            {
                throw new InvalidDataException($"Invalid arguments for '{call.Id}' ({call.Name}): {error.Message}", error);
            }
        }
        return batch;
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
