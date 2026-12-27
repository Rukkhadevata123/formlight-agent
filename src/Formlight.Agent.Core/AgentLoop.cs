using System.Collections.Immutable;
using Formlight.Agent.Core.Loop;

namespace Formlight.Agent.Core;

/// <summary>Runs sequential tool batches for a single user turn with a bounded model request count.</summary>
public sealed class AgentLoop
{
    /// <summary>Maximum read-only tool calls dispatched together in one parallel wave.</summary>
    public const int MaxParallelReads = 4;

    private readonly IModelClient _model;
    private readonly Dictionary<string, IAgentTool> _tools;
    private readonly ImmutableArray<ToolDefinition> _definitions;
    private readonly int _maxRequests;
    private readonly TimeLimits _limits;
    private readonly TimeProvider _clock;
    private readonly bool _record;

    /// <summary>Guidance selected before the first request. Never imported from conversation history.</summary>
    public ImmutableArray<GuidanceItem> Guidance { get; init; } = [];

    /// <summary>Host-side comparison after dispatch drains and before publishing the terminal snapshot.</summary>
    public Func<TurnResult, CancellationToken, Task<GitChanges>>? InspectChangesAsync { get; init; }

    /// <summary>Request one tool-free answer without taking a conversation lease.</summary>
    public bool Aside { get; init; }

    /// <summary>Validated at admission and discarded with this loop.</summary>
    public ImmutableArray<TurnAttachment> Attachments { get; init; } = [];

    /// <summary>Observe the active request. A null fragment signals a new checkpoint, replacing temporary text.</summary>
    public event Action<int, string?>? Progress;

    /// <summary>Phase changes and throttled progress, separate from the draft text stream.</summary>
    public event Action<RequestActivity>? Activity;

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
        using var stop = new CancellationTokenSource();
        var first = -1;
        using var user = cancellationToken.Register(() => Cancel(StopReason.User));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(_limits.TurnSeconds), _clock);
        using var timeout = deadline.Token.Register(() => Cancel(StopReason.TurnTimeout));
        var result = await RunLoopAsync(prompt, null, stop.Token);
        return result.Status == TurnStatus.Cancelled
            ? WithReason(result, first < 0 ? StopReason.UnknownCancellation : (StopReason)first) : result;

        void Cancel(StopReason reason)
        {
            if (Interlocked.CompareExchange(ref first, (int)reason, -1) == -1)
                stop.Cancel();
        }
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
            var stop = turn.BeginFinalization();
            if (stop.HasValue && result.Status == TurnStatus.Completed)
                result = result with { Status = TurnStatus.Cancelled };
            if (result.Status == TurnStatus.Cancelled ||
                result is { Status: TurnStatus.Interrupted, StopReason: null } && stop.HasValue)
            {
                result = WithReason(result, stop ?? StopReason.UnknownCancellation);
            }
            if (snapshot.Review is { } review)
                result = review.Render(result);
            if (InspectChangesAsync is not null)
            {
                Activity?.Invoke(new(result.RequestNumber, _maxRequests, RequestPhase.InspectingChanges, _clock.GetTimestamp(), null, _clock));
                using var inspection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                try { result = result with { Changes = await InspectChangesAsync(result, inspection.Token) }; }
                catch (OperationCanceledException) when (inspection.IsCancellationRequested)
                {
                    result = result with { Changes = new(null, null, [], "", "", "Git 变更核对已中止。") };
                }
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
        var measurements = new TurnMeasurements(_maxRequests, turn, _record, _clock, Activity);
        var progress = new TurnProgress((turn?.Policy ?? HarnessPolicy.Default).RepeatLimit);
        var result = await RunRequestsAsync(prompt, turn, measurements, progress, cancellationToken);
        return measurements.Finish(result with
        {
            Steps = StripToolImages(result.Steps),
            Evidence = progress.Evidence
        });
    }

    private async Task<TurnResult> RunRequestsAsync(string prompt, ConversationTurn? turn, TurnMeasurements measurements,
        TurnProgress progress, CancellationToken cancellationToken)
    {
        var turnStarted = _clock.GetTimestamp();
        var activity = measurements.Activity;
        var history = ImmutableArray<AgentStep>.Empty;
        var turnId = turn?.Snapshot.TurnId ?? Guid.NewGuid();
        var manual = !Aside && ContextCheckpoint.Focus(prompt) is not null;
        ModelContinuation? continuation = null;
        for (var number = 1; number <= _maxRequests; number++)
        {
            activity.Start(number);
            var request = CreateRequest(prompt, turn, progress, history, continuation, number, turnStarted, manual);
            measurements.StartRequest();
            Notify(number, null);
            var response = new ModelResponse();
            ToolBatch? batch = null;
            var retrySeconds = 0;
            var retryKind = "rate-limit";
            var deadline = new ModelDeadline(_limits, _clock, cancellationToken);
            try
            {
                using var cancellation = deadline.Token.Register(() => activity.Move(RequestPhase.Cancelling));
                var interrupted = await ConsumeAsync(request, response, measurements, deadline);
                if (interrupted is not null)
                    return interrupted;

                activity.Move(RequestPhase.Validating);
                if (response.Compaction is not null || manual)
                {
                    var summary = Summary(response);
                    var compacted = StripToolImages(history, summary.Compaction?.ThroughStep).Add(summary);
                    activity.Move(RequestPhase.Saving);
                    if (turn is not null && !turn.TryCompact(number, compacted))
                        return new(TurnStatus.Cancelled, number, history);
                    history = compacted;
                    measurements.ObserveResults(summary);
                    if (manual)
                        return new(TurnStatus.Completed, number, history);
                    progress.ResetRepetition();
                    // Keep the previous provider continuation paired with its original tool receipts.
                    continue;
                }

                if (request.RemainingRequests == 0 && response.HasCalls)
                {
                    if (progress.AnswerOnly != AnswerReason.Budget)
                        throw new InvalidDataException("Tool requested during the answer-only response.");
                    measurements.ValidateBatch(false);
                    return new(TurnStatus.RequestLimit, number, history, "Model requested tools on the final request. No calls ran.");
                }
                batch = ToolBatch.Bind(response, new(turnId, history), _tools);
                if (response.HasCalls)
                    measurements.ValidateBatch(!batch.Rejected);
            }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException or IOException)
            {
                var text = response.Compaction is null ? response.Text : "";
                var partial = text.Length == 0 ? null : new PartialAnswer(text, Usage: response.Completion?.Usage);
                if (deadline.Reason is { } expired)
                    return WithReason(new(TurnStatus.Interrupted, number, history, Partial: partial), expired);
                if (cancellationToken.IsCancellationRequested)
                    return new(TurnStatus.Cancelled, number, history, Partial: partial);
                if (error is ModelHttpException http)
                {
                    measurements.RejectHttp(http.Status);
                    retrySeconds = RetryDelay(http, request, measurements, turnStarted);
                }
                else if (error is IOException or TimeoutException && request.RemainingRequests >= 2 &&
                    !manual && measurements.CanRetryBeforeSend && _limits.MaxRateLimitWaitSeconds >= 1 &&
                    _limits.TurnSeconds - _clock.GetElapsedTime(turnStarted).TotalSeconds > 1)
                {
                    retrySeconds = 1;
                    retryKind = "before-send";
                }
                var reason = error switch
                {
                    OperationCanceledException => StopReason.UnknownCancellation,
                    TimeoutException or ModelHttpException { Status: 408 or 504 } => StopReason.TransportTimeout,
                    ModelHttpException { Status: 429 } => StopReason.RateLimited,
                    ModelHttpException => StopReason.ProviderFailure,
                    _ => StopReason.TransportFailure
                };
                if (retrySeconds == 0)
                {
                    return WithReason(new(TurnStatus.Interrupted, number, history,
                        error is OperationCanceledException ? null : error.Message, partial), reason);
                }
            }
            catch (InvalidDataException error)
            {
                if (response.Completion is not null && response.HasCalls)
                    measurements.ValidateBatch(false);
                return new(TurnStatus.InvalidResponse, number, history, error.Message);
            }
            finally
            {
                deadline.Dispose();
                measurements.EndStream();
            }

            if (batch is null)
            {
                // The previous request deadline has ended. Only the turn deadline governs the wait.
                if (!await measurements.WaitForRetryAsync(retrySeconds, cancellationToken, retryKind))
                    return new(TurnStatus.Cancelled, number, history);
                continue;
            }

            // Prior tool images have now been consumed by the completed model request.
            history = StripToolImages(history);
            var (step, stop) = await batch.ExecuteAsync(request with { History = history }, response, turn, measurements, Notify, cancellationToken);
            continuation = response.Completion!.Continuation;
            history = history.Add(step);
            measurements.ObserveResults(step);
            progress.Observe(step, continuation);
            if (stop is ToolStatus.Uncertain or ToolStatus.Unavailable)
                return new(TurnStatus.Interrupted, number, history, $"Tool execution stopped ({stop}).");
            if (stop == ToolStatus.Cancelled || cancellationToken.IsCancellationRequested)
                return new(TurnStatus.Cancelled, number, history);
            if (turn?.HasBlockingQuestion == true)
                return new(TurnStatus.WaitingForUser, number, history, "Waiting for a user answer.");
            if (step.Exchanges.IsEmpty && (turn is null || turn.TrySeal()))
                return new(turn?.HasPendingQuestions == true ? TurnStatus.WaitingForUser : TurnStatus.Completed, number, history);
        }

        return new(TurnStatus.RequestLimit, _maxRequests, history, "Model request limit reached.");
    }

    private static ImmutableArray<AgentStep> StripToolImages(ImmutableArray<AgentStep> steps, int? count = null)
    {
        var limit = Math.Min(steps.Length, count ?? steps.Length);
        ImmutableArray<AgentStep>.Builder? builder = null;
        for (var i = 0; i < limit; i++)
        {
            var step = steps[i];
            ImmutableArray<ToolExchange>.Builder? exchanges = null;
            for (var j = 0; j < step.Exchanges.Length; j++)
            {
                var exchange = step.Exchanges[j];
                if (exchange.Result.Image is null)
                    continue;
                exchanges ??= step.Exchanges.ToBuilder();
                exchanges[j] = exchange with { Result = exchange.Result with { Image = null } };
            }

            if (exchanges is null)
                continue;
            builder ??= steps.ToBuilder();
            builder[i] = step with { Exchanges = exchanges.MoveToImmutable() };
        }

        return builder is null ? steps : builder.MoveToImmutable();
    }

    private int RetryDelay(ModelHttpException error, ModelRequest request, TurnMeasurements measurements, long started)
    {
        // Leave one ordinary request plus the reserved answer. Never retry a summary or a partial response.
        if (error.Status != 429 || request.RemainingRequests < 2 || !measurements.CanRetry)
            return 0;
        var seconds = Math.Max(1, Math.Ceiling(error.RetryAfter?.TotalSeconds ?? 2));
        var remaining = _limits.TurnSeconds - _clock.GetElapsedTime(started).TotalSeconds;
        return seconds <= _limits.MaxRateLimitWaitSeconds && seconds < remaining ? (int)seconds : 0;
    }

    private void Notify(int number, string? fragment)
    {
        Progress?.Invoke(number, fragment);
    }

    private ModelRequest CreateRequest(string prompt, ConversationTurn? turn, TurnProgress progress,
        ImmutableArray<AgentStep> history, ModelContinuation? continuation, int number, long turnStarted,
        bool manual)
    {
        // A correction that wins the seal gets a fresh chance to change strategy.
        var (instructions, finish, questions, jobs) = turn?.Request(number, history, manual || number == _maxRequests, progress.Stalled)
            ?? (ImmutableArray<TurnInstruction>.Empty, false, ImmutableArray<HumanQuestion>.Empty, ImmutableArray<BackgroundCompletion>.Empty);
        if (instructions.LastOrDefault()?.RequestNumber == number)
            progress.ResetRepetition();
        progress.AnswerOnly = finish ? AnswerReason.User : progress.Stalled ? AnswerReason.Repetition :
            !manual && !Aside && number == _maxRequests ? AnswerReason.Budget : null;
        var remaining = progress.AnswerOnly.HasValue ? 0 : _maxRequests - number;
        return new ModelRequest(number, prompt, _definitions, history, remaining, continuation)
        {
            Reviewing = turn?.Snapshot.Review is not null,
            Planning = turn?.Snapshot.Planning == true,
            Plan = turn?.Snapshot is { Planning: true } or { Editing: true } ? turn.Snapshot.Plan : null,
            Questions = questions,
            JobEvents = jobs,
            Aside = Aside,
            Context = turn?.Context ?? ConversationContext.Empty,
            Policy = turn?.Policy ?? HarnessPolicy.Default,
            Guidance = Guidance,
            Attachments = Attachments,
            Instructions = instructions,
            Record = _record,
            RemainingSeconds = Math.Max(0, _limits.TurnSeconds - (int)_clock.GetElapsedTime(turnStarted).TotalSeconds),
            Evidence = progress.Evidence
        };
    }

    private async Task<TurnResult?> ConsumeAsync(ModelRequest request, ModelResponse response,
        TurnMeasurements measurements, ModelDeadline deadline)
    {
        deadline.ThrowIfCancelled();
        await foreach (var update in _model.StreamAsync(request, deadline.Token))
        {
            // Capture any reported usage even when cancellation races the terminal event.
            measurements.Observe(update);
            if (update is not ResponseIncomplete { Reason: "content_filter" })
                deadline.ThrowIfCancelled();
            deadline.Observe(update);
            measurements.Activity.Observe(update);
            if (update is RequestSending or ReasoningProgress or UsageReported)
                continue;
            if (update is RequestPrepared prepared)
            {
                response.Compaction = prepared.Compaction;
                Notify(request.Number, null);
                continue;
            }
            if (update is ResponseFailed failure && response.Completion is null)
            {
                var draft = response.Compaction is null ? response.Text : "";
                return new TurnResult(TurnStatus.Interrupted, request.Number, request.History, "Model response failed.",
                    new PartialAnswer(draft, Usage: failure.Usage))
                { StopReason = StopReason.ProviderFailure };
            }
            if (update is ResponseIncomplete incomplete && response.Completion is null)
            {
                var message = incomplete.Reason switch
                {
                    "max_output_tokens" => $"Output limit reached (max_output_tokens={incomplete.MaxOutputTokens}).",
                    "content_filter" => "Generation stopped by the provider (content_filter).",
                    _ => "The provider stopped generation without a known reason."
                };
                var draft = response.Compaction is not null || incomplete.Reason == "content_filter" ? "" : response.Text;
                return new TurnResult(TurnStatus.Interrupted, request.Number, request.History, message,
                    new PartialAnswer(draft, incomplete.Reason, incomplete.Usage, incomplete.MaxOutputTokens))
                { StopReason = StopReason.IncompleteResponse };
            }
            response.Append(update);
            if (update is TextDelta text && response.Compaction is null)
                Notify(request.Number, text.Text);
        }

        deadline.ThrowIfCancelled();
        return response.Completion is not null ? null :
            new TurnResult(TurnStatus.Interrupted, request.Number, request.History, "Stream ended without response completion.",
                response.Compaction is null ? new PartialAnswer(response.Text) : null)
            { StopReason = StopReason.IncompleteStream };
    }

    private static AgentStep Summary(ModelResponse response)
    {
        var text = response.Text;
        return response.Compaction is null || response.HasCalls || string.IsNullOrWhiteSpace(text)
            ? throw new InvalidDataException("Expected a complete text-only context summary.")
            : new AgentStep(text, [], response.Completion!.Usage) { Compaction = response.Compaction };
    }
}
