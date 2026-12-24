using System.Collections.Immutable;

namespace Formlight.Agent.Core;

/// <summary>Streams one model response at a time. Tool dispatch belongs to the loop.</summary>
public interface IModelClient
{
    /// <summary>End a successful stream with one <see cref="ResponseCompleted"/> event.</summary>
    IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, CancellationToken cancellationToken);
}

/// <summary>One bounded instruction file or skill index fixed for a turn.</summary>
public sealed record GuidanceItem(string Origin, string Text, string? Note = null);

/// <summary>Transient user-provided evidence. Only the display labels enter the conversation record.</summary>
public abstract record TurnAttachment(string Label)
{
    /// <summary>A verified workspace selection, including the exact path and range in its label.</summary>
    public sealed record Source(string Label, string Text) : TurnAttachment(Label);

    /// <summary>Plain text explicitly selected from another conversation.</summary>
    public sealed record Quote(string Label, string Text) : TurnAttachment(Label);

    /// <summary>A user-written fact or preference whose source is visible in diagnostics.</summary>
    public sealed record Memory(string Label, string Text, TurnLocation? Location = null,
        bool Stale = false, string? StaleReason = null) : TurnAttachment(Label);

    /// <summary>One PNG and the visual input allowance used by the local estimator.</summary>
    public sealed record Image(string Label, ReadOnlyMemory<byte> Png, int EstimatedTokens) : TurnAttachment(Label);
}

/// <summary>One model request. RemainingRequests counts further requests available after this one.</summary>
public sealed record ModelRequest(
    int Number, string Prompt, ImmutableArray<ToolDefinition> Tools, ImmutableArray<AgentStep> History,
    int RemainingRequests, ModelContinuation? Continuation = null)
{
    /// <summary>Read-only review, including when synthesizing a tool-free answer.</summary>
    public bool Reviewing { get; init; }

    /// <summary>Read-only planning.</summary>
    public bool Planning { get; init; }
    /// <summary>Current goal snapshot, separate from tool evidence.</summary>
    public TaskPlan? Plan { get; init; }

    /// <summary>Structured human decisions for the current turn, including their delivery request.</summary>
    public ImmutableArray<HumanQuestion> Questions { get; init; } = [];

    /// <summary>Completed background operations available to the model as structured evidence.</summary>
    public ImmutableArray<BackgroundCompletion> JobEvents { get; init; } = [];

    /// <summary>A non-persistent question with no execution tools or continuation.</summary>
    public bool Aside { get; init; }

    /// <summary>Bounded, untrusted evidence from earlier turns in the selected conversation.</summary>
    public ConversationContext Context { get; init; } = ConversationContext.Empty;

    /// <summary>Frozen turn policy, also used when rebuilding the input.</summary>
    public HarnessPolicy Policy { get; init; } = HarnessPolicy.Default;

    /// <summary>Conventions and skill discovery supplied by the host, separate from the task.</summary>
    public ImmutableArray<GuidanceItem> Guidance { get; init; } = [];

    /// <summary>Resent only within this turn. Excluded from compaction and recording.</summary>
    public ImmutableArray<TurnAttachment> Attachments { get; init; } = [];

    /// <summary>Host instructions received during this turn, ordered by delivery request.</summary>
    public ImmutableArray<TurnInstruction> Instructions { get; init; } = [];

    /// <summary>Time left on the turn clock at the start of this request, including any tool execution.</summary>
    public int RemainingSeconds { get; init; }

    /// <summary>Opt into a bounded, sanitized request inspection for this turn only.</summary>
    public bool Record { get; init; }

    /// <summary>Observed changes and checks before this request.</summary>
    public TurnEvidence? Evidence { get; init; }
}

/// <summary>Opaque state returned only to the same model on its next request in this turn.</summary>
public abstract class ModelContinuation
{
    /// <summary>Whether the model has the entire range in its current input, after any omissions.</summary>
    public virtual bool Covers(ToolObservation.Page page)
    {
        return false;
    }
}

/// <summary>Token counts reported by the provider for one response.</summary>
public sealed record TokenUsage(int Input, int Output, int? CachedInput = null, int? CacheWrite = null, int? ReasoningOutput = null)
{
    /// <summary>Calculated when usage arrives so later price changes cannot reprice history.</summary>
    public RequestCost? Cost { get; init; }
}

/// <summary>A provider-independent part of a single streamed response.</summary>
public abstract record ModelEvent;

/// <summary>Input has passed local checks and is being handed to the provider transport.</summary>
public sealed record RequestSending : ModelEvent;

/// <summary>Usage from the transport, independent of whether the response passes protocol validation.</summary>
public sealed record UsageReported(TokenUsage Usage) : ModelEvent;

/// <summary>More assistant text.</summary>
public sealed record TextDelta(string Text) : ModelEvent;

/// <summary>Nonempty provider reasoning fragment. No content is carried in this event.</summary>
public sealed record ReasoningProgress : ModelEvent;

/// <summary>Starts a call. Its ID must be unique within this response.</summary>
public sealed record CallStarted(string Id, string Name) : ModelEvent;

/// <summary>Appends part of the JSON argument object to the identified call.</summary>
public sealed record ArgumentsDelta(string Id, string Fragment) : ModelEvent;

/// <summary>Closes one call without authorizing dispatch of the batch.</summary>
public sealed record CallCompleted(string Id) : ModelEvent;

/// <summary>Signals that the whole response completed successfully.</summary>
public sealed record ResponseCompleted(TokenUsage? Usage = null, ModelContinuation? Continuation = null,
    ProviderReport? Report = null) : ModelEvent;

/// <summary>The provider stopped generation before completing the response. No pending calls are authorized.</summary>
public sealed record ResponseIncomplete(string? Reason, TokenUsage? Usage, int MaxOutputTokens,
    ProviderReport? Report = null) : ModelEvent;

/// <summary>An explicit failure event after the provider opened the stream.</summary>
public sealed record ResponseFailed(TokenUsage? Usage, ProviderReport? Report) : ModelEvent;

/// <summary>Visible text from an interrupted stream. This is never an accepted step or provider continuation.</summary>
public sealed record PartialAnswer(string Text, string? Reason = null, TokenUsage? Usage = null, int? MaxOutputTokens = null);

/// <summary>Why the loop stopped.</summary>
public enum TurnStatus
{
    /// <summary>The model finished with no further tool calls.</summary>
    Completed,
    /// <summary>The stream ended without confirmation or failed during transport.</summary>
    Interrupted,
    /// <summary>A malformed response or invalid batch was rejected before dispatch.</summary>
    InvalidResponse,
    /// <summary>The caller cancelled the turn.</summary>
    Cancelled,
    /// <summary>The last permitted request produced more calls.</summary>
    RequestLimit,
    /// <summary>Released the writer while waiting for a user decision.</summary>
    WaitingForUser
}

/// <summary>Usage coverage, latest confirmed report and total when all requests reported.</summary>
public readonly record struct TurnUsage(int ReportCount, (int Number, TokenUsage Usage)? Latest, (long Input, long Output)? Total);

/// <summary>The terminal request number and accepted steps, including any individual tool failures.</summary>
public sealed record TurnResult(
    TurnStatus Status, int RequestNumber, ImmutableArray<AgentStep> Steps, string? Error = null, PartialAnswer? Partial = null)
{
    /// <summary>Bounded local comparison observed after tool execution.</summary>
    public GitChanges? Changes { get; init; }

    /// <summary>Unavailable for historical turns without measurements.</summary>
    public TurnDiagnostics? Diagnostics { get; init; }

    /// <summary>Present only when requested explicitly. Replay has no execution or network capabilities.</summary>
    public TurnRecording? Recording { get; init; }

    /// <summary>Tool evidence at termination. Completed describes the response, not task success.</summary>
    public TurnEvidence? Evidence { get; init; }

    /// <summary>Observed cause of cancellation or loss of the model stream, if available.</summary>
    public StopReason? StopReason { get; init; }

    /// <summary>The local deadline reached, in seconds.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>One-based request that produced the accepted step at this zero-based index.</summary>
    public int RequestForStep(int index)
    {
        return Diagnostics?.Retry is { } retry && index >= retry.AfterRequest - 1 ? index + 2 : index + 1;
    }

    /// <summary>Refused and interrupted requests have no accepted step.</summary>
    public int? StepIndexFor(int number)
    {
        var index = number - 1;
        if (Diagnostics?.Retry is { } retry && number >= retry.AfterRequest)
        {
            if (number == retry.AfterRequest)
                return null;
            index--;
        }
        return index >= 0 && index < Steps.Length ? index : null;
    }

    /// <summary>Only accepted requests can supply a step, never a rate limit or an unfinished response.</summary>
    public AgentStep? StepFor(int number)
    {
        return StepIndexFor(number) is { } index ? Steps[index] : null;
    }

    /// <summary>Diff ranges in requests with accepted replies, up to and including a commit decision.</summary>
    public ImmutableArray<DiffRange> VisibleDiff(Guid outputId, int throughRequest)
    {
        if (Diagnostics is null)
            return [];
        var spans = Diagnostics.Requests.Take(throughRequest).Where((_, index) => StepIndexFor(index + 1).HasValue)
            .SelectMany(r => r.Input?.Diffs ?? []).Where(s => s.OutputId == outputId).OrderBy(s => s.Start);
        List<DiffRange> merged = [];
        foreach (var part in spans)
        {
            if (merged.Count == 0 || merged[^1].End < part.Start)
                merged.Add(part);
            else if (part.End > merged[^1].End)
                merged[^1] = merged[^1] with { End = part.End };
        }
        return [.. merged];
    }

    /// <summary>Billing is per request, including completions rejected before a step could be published.</summary>
    public TokenUsage? UsageAt(int number)
    {
        return number <= 0 || number > RequestNumber ? null :
            Diagnostics?.Requests.ElementAtOrDefault(number - 1)?.Usage ??
            StepFor(number)?.Usage ?? (number == RequestNumber ? Partial?.Usage : null);
    }

    /// <summary>Reports in request order. A missing reply is not a zero-token response.</summary>
    public IEnumerable<TokenUsage> Reports()
    {
        return Enumerable.Range(1, RequestNumber).Select(UsageAt).OfType<TokenUsage>();
    }

    /// <summary>Read each reported request once, including rejected or interrupted responses.</summary>
    public TurnUsage SummarizeUsage()
    {
        long input = 0, output = 0;
        var count = 0;
        (int, TokenUsage)? latest = null;
        foreach (var number in Enumerable.Range(1, RequestNumber))
        {
            if (UsageAt(number) is not { } usage)
                continue;
            count++;
            latest = (number, usage);
            input += usage.Input;
            output += usage.Output;
        }
        return new(count, latest, count == RequestNumber ? (input, output) : null);
    }

    /// <summary>Count known usage without presenting an incomplete sum as the total.</summary>
    public (long Input, long Output)? TotalUsage()
    {
        return SummarizeUsage().Total;
    }
}

/// <summary>Assistant text and all accepted calls in their original start order.</summary>
public sealed record AgentStep(string Text, ImmutableArray<ToolExchange> Exchanges, TokenUsage? Usage = null)
{
    /// <summary>Only successful summary steps become durable context boundaries. Text holds the summary.</summary>
    public ContextCheckpoint? Compaction { get; init; }

    /// <summary>One invalid argument prevents dispatch of every call in the batch.</summary>
    public bool RejectedBatch()
    {
        return Exchanges.Any(e => e.Result.Status == ToolStatus.InvalidArguments);
    }

    /// <summary>Keep IDs and diagnostics, but never resubmit arguments from an undispatched rejected batch.</summary>
    public ImmutableArray<ToolExchange> ModelExchanges()
    {
        return RejectedBatch()
            ? [.. Exchanges.Select(e => e with { Call = e.Call with { Arguments = "{}" } })]
            : Exchanges;
    }
}

/// <summary>Pairs a tool's result with the exact request that produced it.</summary>
public sealed record ToolExchange(ToolCall Call, ToolResult Result)
{
    /// <summary>Dispatch to completion, including any queue wait. Absent when not executed.</summary>
    public long? DurationMs { get; init; }
}
