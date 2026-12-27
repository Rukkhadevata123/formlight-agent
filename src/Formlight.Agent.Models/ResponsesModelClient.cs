using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models.Responses;
using OpenAI.Responses;

namespace Formlight.Agent.Models;

// Only this adapter depends on the SDK's experimental Responses surface.
#pragma warning disable OPENAI001

/// <summary>A stateless Responses API transport. One stream issues one request and never executes tools.</summary>
public sealed class ResponsesModelClient : IModelClient
{
    private readonly ResponsesClient _client;
    private readonly string _model;
    private readonly int _maxInputTokens;
    private readonly int _maxOutputTokens;
    private readonly string _apiKey;
    private readonly TokenRates? _rates;
    private ResponsesModelClient? _summary;
    internal string? ModelLabel { get; set; }

    internal void UseSummary(ResponsesModelClient client)
    {
        _summary = client;
    }

    /// <summary>Configured effort for this turn. A null value omits the request parameter.</summary>
    public string? ReasoningEffort { get; }

    /// <summary>Use a dedicated caller-owned HTTP client with redirects disabled and a trusted API base URI.</summary>
    public ResponsesModelClient(HttpClient http, Uri endpoint, string apiKey, string model,
        int maxOutputTokens = TokenLimits.MaxOutput, string? reasoningEffort = null, int maxInputTokens = TokenLimits.DefaultInput,
        ModelCapabilities? capabilities = null, TokenRates? rates = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _apiKey = apiKey;
        TokenLimits.Validate(maxInputTokens, maxOutputTokens, capabilities?.ContextWindow ?? TokenLimits.ContextWindow,
            capabilities?.MaxOutputTokens ?? TokenLimits.MaxOutput);
        _rates = rates;
        _rates?.Validate();
        if (!ModelEndpoint.IsAllowed(endpoint))
            throw new ArgumentException("Expected an HTTPS or local loopback HTTP API base URL.", nameof(endpoint));
        var options = new ResponsesClientOptions
        {
            Endpoint = endpoint,
            NetworkTimeout = TimeSpan.FromDays(1),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        options.AddPolicy(ModelEndpoint.RejectRedirects, PipelinePosition.PerCall);
        _client = new ResponsesClient(new ApiKeyCredential(apiKey), options);
        _model = model;
        _maxInputTokens = maxInputTokens;
        _maxOutputTokens = maxOutputTokens;
        ReasoningEffort = reasoningEffort;
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var events = ReadAsync(request, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (await MoveNextAsync(events, cancellationToken))
            yield return events.Current;
    }

    // SDK errors may include response bodies. Never expose those to the caller or tool logs.
    private static async Task<bool> MoveNextAsync(IAsyncEnumerator<ModelEvent> events, CancellationToken token)
    {
        try
        {
            return await events.MoveNextAsync();
        }
        catch (ClientResultException error)
        {
            if (error.Status is < 300 or > 599)
                throw new IOException("Model connection interrupted.");
            TimeSpan? retryAfter = null;
            if (error.Status == 429 && error.GetRawResponse()?.Headers.TryGetValue("Retry-After", out var value) == true)
            {
                // Never shorten an invalid or unbounded server delay to the default.
                retryAfter = RetryConditionHeaderValue.TryParse(value, out var hint)
                    ? hint.Delta ?? hint.Date - DateTimeOffset.UtcNow : TimeSpan.MaxValue;
            }
            throw new ModelHttpException(error.Status, retryAfter);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Model transport timed out.");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new IOException("Model connection interrupted.");
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException("Invalid Responses API event.");
        }
    }

    // Probe and rebuild locally. Only the final measured request can reach the transport.
    private ResponsesInput PrepareInput(ModelRequest request, CancellationToken token, out CompactionPlan? plan)
    {
        var input = Fit(request);
        plan = CompactionPlan.Select(request, input.Measurement, _maxInputTokens);
        if (plan is { Focus: null } &&
            ResponsesInput.TrimOlderReads(request, _maxInputTokens, input.Measurement?.EstimatedTokens, token) is { } trimmed)
        {
            input = Fit(trimmed);
            plan = CompactionPlan.Select(request, input.Measurement, _maxInputTokens);
        }
        // An independent summary client fits its own input against its own window in ReadAsync.
        if (plan is not null && _summary is not null)
            return input;
        if (plan is not null)
            input = Fit(request, plan);
        if (input.Measurement is null && (!request.History.IsEmpty || plan is not null))
        {
            input = new ResponsesInput(this, request, _model, _maxInputTokens, _maxOutputTokens, _apiKey, token, reduced: true, plan);
        }
        if (input.Measurement is null && plan is null && ResponsesInput.HasPendingToolImage(request))
        {
            input = new ResponsesInput(this, request, _model, _maxInputTokens, _maxOutputTokens, _apiKey, token,
                reduced: !request.History.IsEmpty, plan: null, omitToolImages: true);
        }
        return input;

        ResponsesInput Fit(ModelRequest source, CompactionPlan? checkpoint = null)
        {
            var prepared = new ResponsesInput(this, source, _model, _maxInputTokens, _maxOutputTokens, _apiKey, token, plan: checkpoint);
            return prepared.SmallerBudget is { } smaller
                ? new ResponsesInput(this, source, _model, _maxInputTokens, _maxOutputTokens, _apiKey, token, plan: checkpoint, budget: smaller)
                : prepared;
        }
    }

    private async IAsyncEnumerable<ModelEvent> ReadAsync(ModelRequest request,
        [EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var input = PrepareInput(request, token, out var plan);
        var client = this;
        if (plan is not null && _summary is { } alternate)
        {
            client = alternate;
            var text = request with { Continuation = null, Attachments = [] };
            input = new ResponsesInput(alternate, text, alternate._model, alternate._maxInputTokens,
                alternate._maxOutputTokens, alternate._apiKey, token, plan: plan);
            if (input.Measurement is null)
            {
                input = new ResponsesInput(alternate, text, alternate._model, alternate._maxInputTokens,
                    alternate._maxOutputTokens, alternate._apiKey, token, reduced: true, plan: plan);
            }
        }
        await foreach (var item in client.StreamPreparedAsync(request, input, token))
            yield return item;
    }

    private async IAsyncEnumerable<ModelEvent> StreamPreparedAsync(ModelRequest request, ResponsesInput input,
        [EnumeratorCancellation] CancellationToken token)
    {
        var measurement = input.Measurement ?? throw new InvalidDataException(
            request.Context.Pins.IsEmpty
                ? $"Estimated input exceeds {_maxInputTokens} tokens. Cannot fit required context and receipts. Shorten the request or tool output."
                : $"固定消息与必要上下文超出 {_maxInputTokens} token 输入预算，请取消部分固定或缩短问题。");
        yield return measurement with { ModelLabel = ModelLabel ?? _model };
        var checkpoint = measurement.Compaction is not null;
        yield return new RequestSending();
        await using var stream = await _client.CreateResponseStreamingAsync(input.Options, token);
        var state = new ResponsesStream();
        var published = new PublishedReasoning(_apiKey);
        await foreach (var update in stream.WithCancellation(token))
        {
            published.Observe(update);
            if (update is StreamingResponseFailedUpdate or StreamingResponseErrorUpdate)
            {
                var failed = (update as StreamingResponseFailedUpdate)?.Response;
                yield return new ResponseFailed(Usage(failed?.Usage), failed is null ? null : published.Report(failed, filtered: true));
                yield break;
            }
            if (update is StreamingResponseReasoningTextDeltaUpdate { Delta.Length: > 0 } or
                StreamingResponseReasoningSummaryTextDeltaUpdate { Delta.Length: > 0 })
            {
                yield return new ReasoningProgress();
            }
            if (update is StreamingResponseIncompleteUpdate incomplete)
            {
                var result = incomplete.Response;
                if (result?.Status != ResponseStatus.Incomplete)
                    throw new InvalidDataException("Invalid incomplete response.");
                var reason = result.IncompleteStatusDetails?.Reason?.ToString() switch
                {
                    "max_output_tokens" => "max_output_tokens",
                    "content_filter" => "content_filter",
                    _ => null
                };
                if (!state.HasText && reason != "content_filter" && result.GetOutputText() is { Length: > 0 } draft)
                    yield return new TextDelta(draft);
                yield return new ResponseIncomplete(reason, Usage(result.Usage), input.Measurement.OutputLimit,
                    published.Report(result, reason == "content_filter"));
                yield break;
            }
            if (update is StreamingResponseCompletedUpdate completed)
            {
                var result = completed.Response ?? throw new InvalidDataException("Missing completed response.");
                var usage = Usage(result.Usage);
                if (usage is not null)
                    yield return new UsageReported(usage);
                state.Verify(result);
                if (!state.HasText && result.GetOutputText() is { Length: > 0 } text)
                    yield return new TextDelta(text);
                yield return new ResponseCompleted(usage,
                    checkpoint ? null : input.Continue(result), published.Report(result));
                continue;
            }
            foreach (var item in state.Append(update))
            {
                yield return (request.RemainingRequests == 0 || checkpoint) && item is CallStarted
                    ? throw new InvalidDataException("Tool requested during the answer-only response.")
                    : item;
            }
        }
    }

    private TokenUsage? Usage(ResponseTokenUsage? usage)
    {
        return ParseUsage(usage, _rates);
    }

    internal static TokenUsage? ParseUsage(ResponseTokenUsage? usage, TokenRates? rates)
    {
        if (usage is null)
            return null;
        // The SDK initializes missing detail counters to zero. Do not report those as measured hits.
        var tokens = new TokenUsage(usage.InputTokenCount, usage.OutputTokenCount,
            usage.InputTokenDetails?.CachedTokenCount is > 0 and var read ? read : null,
            usage.InputTokenDetails?.CacheWriteTokenCount is > 0 and var written ? written : null,
            usage.OutputTokenDetails?.ReasoningTokenCount is > 0 and var reasoning ? reasoning : null);
        // Some compatible services extend usage with a numeric cost and explicit currency.
        var fields = JsonElement.Parse(ModelReaderWriter.Write(usage).ToMemory().Span);
        RequestCost? cost = null;
        if (fields.TryGetProperty("cost", out var price) && price.ValueKind == JsonValueKind.Number &&
            price.TryGetDecimal(out var amount) && amount is >= 0 and <= 1_000_000_000m &&
            fields.TryGetProperty("cost_currency", out var code) && code.ValueKind == JsonValueKind.String &&
            TokenRates.ValidCurrency(code.GetString()))
        {
            cost = new(code.GetString()!, amount, true);
        }
        return tokens with { Cost = cost ?? rates?.Estimate(tokens) };
    }
}
#pragma warning restore OPENAI001
