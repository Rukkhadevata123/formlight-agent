using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models.Responses;
using OpenAI.Responses;

namespace Formlight.Agent.Models;

#pragma warning disable OPENAI001 // Responses streaming APIs are marked experimental by the OpenAI SDK.

/// <summary>Outcome of an individual capability check in a connectivity probe.</summary>
public enum ProbeCheckState
{
    /// <summary>The capability was directly observed and verified.</summary>
    Confirmed,
    /// <summary>The capability was not observed or not reached.</summary>
    Unconfirmed,
    /// <summary>The endpoint rejected or violated the expected contract.</summary>
    Failed
}

/// <summary>Result of one capability check during a connectivity probe.</summary>
public sealed record ProbeStage(string Name, ProbeCheckState State, string Detail);

/// <summary>Structured report from an opt-in connectivity test against a configured provider.</summary>
public sealed record ConnectivityReport(
    string ProviderId,
    string Endpoint,
    string Model,
    int ModelRequests,
    int MaxModelRequests,
    ProbeStage Directory,
    ProbeStage FirstEvent,
    ProbeStage FunctionCall,
    ProbeStage Continuation,
    TokenUsage? Usage,
    string Summary,
    string? Error = null)
{
    /// <summary>True when at least one valid streaming response completed without error.</summary>
    public bool Ready => FirstEvent.State == ProbeCheckState.Confirmed && Error is null;
}

/// <summary>Opt-in, isolated probe for model directory, streaming Responses, function calling and tool continuation.</summary>
public static class ModelConnectivityProbe
{
    /// <summary>Maximum number of model Responses requests issued by one probe.</summary>
    public const int MaxModelRequests = 2;

    /// <summary>Synthetic, side-effect-free probe function name.</summary>
    public const string ProbeToolName = "echo_probe";

    private const string ProbeToken = "probe-ok";
    private const string ProbeInstructions =
        "Minimal connectivity check. Call echo_probe once with {\"token\":\"probe-ok\"}, then reply briefly with the returned echo value. Do not assume any workspace, files, or prior conversation.";
    private const string ProbePrompt =
        "Call echo_probe with token \"probe-ok\" and reply with the returned echo value.";
    private static readonly BinaryData ProbeSchema = BinaryData.FromString(
        """{"type":"object","properties":{"token":{"type":"string"}},"required":["token"],"additionalProperties":false}""");

    internal static async Task<ConnectivityReport> RunAsync(HttpClient http, Uri endpoint, string key,
        ProviderChoice selected, string? effort, CancellationToken token)
    {
        ModelEndpoint.RequireValid(endpoint);
        var redactor = new OutputRedactor(key);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));

        var (directory, stopError) = await CheckDirectoryAsync(http, endpoint, key, selected.Model, deadline.Token);
        if (stopError is not null)
        {
            return new(
                selected.Id,
                endpoint.AbsoluteUri,
                selected.Model,
                0,
                MaxModelRequests,
                directory,
                new("首个有效事件", ProbeCheckState.Unconfirmed, "未确认（目录请求已被拒绝或重定向，已停止继续探测）"),
                new("函数调用", ProbeCheckState.Unconfirmed, "未确认"),
                new("续接成功", ProbeCheckState.Unconfirmed, "未确认"),
                null,
                stopError,
                stopError);
        }

        var clientOptions = new ResponsesClientOptions
        {
            Endpoint = endpoint,
            NetworkTimeout = TimeSpan.FromDays(1),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        clientOptions.AddPolicy(ModelEndpoint.RejectRedirects, PipelinePosition.PerCall);
        var client = new ResponsesClient(new ApiKeyCredential(key), clientOptions);
        var maxOutput = Math.Min(selected.MaxOutputTokens, 256);
        var firstOptions = CreateOptions(selected.Model, maxOutput, effort, includeTool: true);
        firstOptions.InputItems.Add(ResponseItem.CreateUserMessageItem(ProbePrompt));

        var first = await StreamOnceAsync(client, firstOptions, selected.Settings.Rates, token, deadline.Token);
        if (first.Error is not null)
        {
            var firstStage = first.SawEvent
                ? new ProbeStage("首个有效事件", ProbeCheckState.Confirmed, "已收到首个事件，但响应未完整结束")
                : new ProbeStage("首个有效事件", ProbeCheckState.Failed, first.Error);
            return new(
                selected.Id,
                endpoint.AbsoluteUri,
                selected.Model,
                1,
                MaxModelRequests,
                directory,
                firstStage,
                new("函数调用", ProbeCheckState.Unconfirmed, "未确认（首次请求未完成）"),
                new("续接成功", ProbeCheckState.Unconfirmed, "未确认"),
                first.Usage,
                first.Error,
                first.Error);
        }

        var firstConfirmed = new ProbeStage("首个有效事件", ProbeCheckState.Confirmed, "已确认（收到完整流式响应）");
        var calls = first.Completed!.OutputItems.OfType<FunctionCallResponseItem>().ToArray();
        if (calls.Length == 0)
        {
            return new(
                selected.Id,
                endpoint.AbsoluteUri,
                selected.Model,
                1,
                MaxModelRequests,
                directory,
                firstConfirmed,
                new("函数调用", ProbeCheckState.Unconfirmed, "未确认（模型直接返回文本，未触发模拟函数调用）"),
                new("续接成功", ProbeCheckState.Unconfirmed, "未确认（未触发函数调用，未执行结果回传）"),
                first.Usage,
                "已确认流式响应可用；函数调用与结果续接未确认。");
        }

        var outputs = new List<(string CallId, string Output)>(calls.Length);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.CallId))
            {
                const string message = "模型返回的函数调用缺少 call_id。";
                return new(
                    selected.Id,
                    endpoint.AbsoluteUri,
                    selected.Model,
                    1,
                    MaxModelRequests,
                    directory,
                    firstConfirmed,
                    new("函数调用", ProbeCheckState.Failed, message),
                    new("续接成功", ProbeCheckState.Unconfirmed, "未确认（调用标识无效，未发送续接请求）"),
                    first.Usage,
                    message,
                    message);
            }
            if (call.FunctionName != ProbeToolName)
            {
                var safeName = redactor.Text(call.FunctionName);
                var message = $"模型调用了非探测函数：{safeName}。";
                return new(
                    selected.Id,
                    endpoint.AbsoluteUri,
                    selected.Model,
                    1,
                    MaxModelRequests,
                    directory,
                    firstConfirmed,
                    new("函数调用", ProbeCheckState.Failed, message),
                    new("续接成功", ProbeCheckState.Unconfirmed, "未确认（未执行未声明函数）"),
                    first.Usage,
                    message,
                    message);
            }
            if (!TryEchoArguments(call.FunctionArguments?.ToString(), out var echoToken))
            {
                const string message = "模拟函数参数不是有效的 JSON 对象。";
                return new(
                    selected.Id,
                    endpoint.AbsoluteUri,
                    selected.Model,
                    1,
                    MaxModelRequests,
                    directory,
                    firstConfirmed,
                    new("函数调用", ProbeCheckState.Failed, message),
                    new("续接成功", ProbeCheckState.Unconfirmed, "未确认（参数无效，未发送续接请求）"),
                    first.Usage,
                    message,
                    message);
            }
            var payload = JsonSerializer.Serialize(new { ok = true, echo = echoToken });
            outputs.Add((call.CallId, payload));
        }

        var safeCallId = redactor.Text(calls[0].CallId);
        var callConfirmed = new ProbeStage("函数调用", ProbeCheckState.Confirmed,
            $"已确认（收到 {ProbeToolName} 调用，call_id={safeCallId}）");

        var secondOptions = CreateOptions(selected.Model, maxOutput, effort, includeTool: false);
        secondOptions.InputItems.Add(ResponseItem.CreateUserMessageItem(ProbePrompt));
        foreach (var item in first.Completed.OutputItems)
            secondOptions.InputItems.Add(item);
        foreach (var (callId, output) in outputs)
            secondOptions.InputItems.Add(ResponseItem.CreateFunctionCallOutputItem(callId, output));

        var second = await StreamOnceAsync(client, secondOptions, selected.Settings.Rates, token, deadline.Token);
        var totalUsage = CombineUsage(first.Usage, second.Usage, selected.Settings.Rates);
        if (second.Error is not null)
        {
            return new(
                selected.Id,
                endpoint.AbsoluteUri,
                selected.Model,
                2,
                MaxModelRequests,
                directory,
                firstConfirmed,
                callConfirmed,
                new("续接成功", ProbeCheckState.Failed, second.Error),
                totalUsage,
                second.Error,
                second.Error);
        }

        if (second.Completed!.OutputItems.OfType<FunctionCallResponseItem>().Any())
        {
            const string message = "续接请求禁用工具后，模型仍返回了函数调用。";
            return new(
                selected.Id,
                endpoint.AbsoluteUri,
                selected.Model,
                2,
                MaxModelRequests,
                directory,
                firstConfirmed,
                callConfirmed,
                new("续接成功", ProbeCheckState.Failed, message),
                totalUsage,
                message,
                message);
        }

        var continuationConfirmed = new ProbeStage("续接成功", ProbeCheckState.Confirmed,
            "已确认（已回传调用 ID 与模拟结果并收到续接回复）");
        var summary = directory.State == ProbeCheckState.Confirmed
            ? "连通性测试通过：目录、流式事件、函数调用与结果续接均已确认。"
            : "连通性测试通过：流式事件、函数调用与结果续接均已确认（目录未确认）。";
        return new(
            selected.Id,
            endpoint.AbsoluteUri,
            selected.Model,
            2,
            MaxModelRequests,
            directory,
            firstConfirmed,
            callConfirmed,
            continuationConfirmed,
            totalUsage,
            summary);
    }

    private static CreateResponseOptions CreateOptions(string model, int maxOutput, string? effort, bool includeTool)
    {
        var options = new CreateResponseOptions
        {
            Model = model,
            StreamingEnabled = true,
            StoredOutputEnabled = false,
            MaxOutputTokenCount = maxOutput,
            Instructions = ProbeInstructions
        };
        if (effort is not null)
            options.ReasoningOptions = new() { ReasoningEffortLevel = new ResponseReasoningEffortLevel(effort) };
        if (includeTool)
        {
            options.Tools.Add(ResponseTool.CreateFunctionTool(ProbeToolName, ProbeSchema, false,
                "Side-effect-free probe tool that echoes the provided token."));
        }
        return options;
    }

    private static async Task<(ProbeStage Stage, string? StopError)> CheckDirectoryAsync(
        HttpClient http, Uri endpoint, string key, string model, CancellationToken token)
    {
        var url = endpoint.AbsoluteUri.TrimEnd('/') + "/models";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            message.Headers.Authorization = new("Bearer", key);
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (status is >= 300 and <= 399 ||
                (response.RequestMessage?.RequestUri is { } finalUri && finalUri.AbsoluteUri != url))
            {
                var detail = status is >= 300 and <= 399
                    ? $"服务端返回重定向 (HTTP {status})，已拒绝跟随。"
                    : "服务端触发重定向，已拒绝跟随。";
                return (new("目录可用", ProbeCheckState.Failed, detail), detail);
            }
            if (status is 401 or 403)
            {
                var detail = $"认证被拒绝 (HTTP {status})，请检查 API Key 与端点。";
                return (new("目录可用", ProbeCheckState.Failed, detail), detail);
            }
            if (status is 404 or 405 or 501)
            {
                return (new("目录可用", ProbeCheckState.Unconfirmed, $"未确认（服务端未提供 /models，HTTP {status}）"), null);
            }
            if (!response.IsSuccessStatusCode)
            {
                return (new("目录可用", ProbeCheckState.Unconfirmed, $"未确认（/models 返回 HTTP {status}）"), null);
            }

            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, timeout.Token);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            var count = 0;
            var listed = false;
            foreach (var item in document.RootElement.GetProperty("data").EnumerateArray())
            {
                var id = item.GetProperty("id").GetString();
                if (id is null || id.Contains(key, StringComparison.Ordinal))
                    return (new("目录可用", ProbeCheckState.Failed, "目录响应包含无效或敏感内容。"), null);
                count++;
                if (id == model)
                    listed = true;
            }
            var note = listed ? $"已确认（目录返回 {count} 个模型，包含 {model}）" : $"已确认（目录返回 {count} 个模型，未列出 {model}）";
            return (new("目录可用", ProbeCheckState.Confirmed, note), null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException
            or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return (new("目录可用", ProbeCheckState.Unconfirmed, "未确认（无法获取或解析模型目录）"), null);
        }
    }

    private sealed record StreamAttempt(bool SawEvent, ResponseResult? Completed, TokenUsage? Usage, string? Error);

    private static async Task<StreamAttempt> StreamOnceAsync(ResponsesClient client, CreateResponseOptions options,
        TokenRates? rates, CancellationToken callerToken, CancellationToken deadlineToken)
    {
        var sawEvent = false;
        TokenUsage? usage = null;
        try
        {
            await using var stream = await client.CreateResponseStreamingAsync(options, deadlineToken);
            var state = new ResponsesStream();
            ResponseResult? completed = null;
            await foreach (var update in stream.WithCancellation(deadlineToken))
            {
                if (update is StreamingResponseCreatedUpdate or StreamingResponseOutputTextDeltaUpdate { Delta.Length: > 0 }
                    or StreamingResponseReasoningTextDeltaUpdate { Delta.Length: > 0 }
                    or StreamingResponseReasoningSummaryTextDeltaUpdate { Delta.Length: > 0 }
                    or StreamingResponseOutputItemAddedUpdate or StreamingResponseFunctionCallArgumentsDeltaUpdate
                    or StreamingResponseOutputItemDoneUpdate or StreamingResponseCompletedUpdate
                    or StreamingResponseIncompleteUpdate)
                {
                    sawEvent = true;
                }
                if (update is StreamingResponseFailedUpdate or StreamingResponseErrorUpdate)
                {
                    var failed = (update as StreamingResponseFailedUpdate)?.Response;
                    usage = ResponsesModelClient.ParseUsage(failed?.Usage, rates);
                    return new(sawEvent, null, usage, "服务端返回失败事件。");
                }
                if (update is StreamingResponseIncompleteUpdate incomplete)
                {
                    var result = incomplete.Response;
                    usage = ResponsesModelClient.ParseUsage(result?.Usage, rates);
                    var reason = result?.IncompleteStatusDetails?.Reason?.ToString() ?? "incomplete";
                    return new(sawEvent, null, usage, $"响应提前结束（{reason}）。");
                }
                if (update is StreamingResponseCompletedUpdate done)
                {
                    completed = done.Response ?? throw new InvalidDataException("Missing completed response.");
                    usage = ResponsesModelClient.ParseUsage(completed.Usage, rates);
                    state.Verify(completed);
                    continue;
                }
                foreach (var _ in state.Append(update)) { }
            }
            return completed is null
                ? new(sawEvent, null, usage, "响应流在完成前中断，未收到完成事件。")
                : new(true, completed, usage, null);
        }
        catch (ClientResultException error)
        {
            var detail = error.Status switch
            {
                >= 300 and <= 399 => $"服务端返回重定向 (HTTP {error.Status})，已拒绝跟随。",
                401 or 403 => $"认证被拒绝 (HTTP {error.Status})，请检查 API Key 与端点。",
                >= 400 and <= 599 => $"服务端拒绝请求 (HTTP {error.Status})。",
                _ => "模型连接中断。"
            };
            return new(sawEvent, null, usage, detail);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new(sawEvent, null, usage, "探测请求超时。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return new(sawEvent, null, usage, sawEvent ? "收到部分事件后连接中断。" : "无法连接模型端点或连接中断。");
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or FormatException
            or InvalidOperationException or KeyNotFoundException)
        {
            return new(sawEvent, null, usage, "响应不符合 Responses 流式协议。");
        }
    }

    private static bool TryEchoArguments(string? arguments, out string token)
    {
        token = ProbeToken;
        if (string.IsNullOrWhiteSpace(arguments))
            return false;
        try
        {
            using var document = JsonDocument.Parse(arguments);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (document.RootElement.TryGetProperty("token", out var value) && value.ValueKind == JsonValueKind.String)
            {
                var supplied = value.GetString() ?? "";
                if (supplied.Length > 0 && supplied.Length <= 64 && !supplied.Any(char.IsControl))
                    token = supplied;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static TokenUsage? CombineUsage(TokenUsage? first, TokenUsage? second, TokenRates? rates)
    {
        if (first is null)
            return second;
        if (second is null)
            return first;
        var combined = new TokenUsage(
            first.Input + second.Input,
            first.Output + second.Output,
            first.CachedInput is not null || second.CachedInput is not null ? (first.CachedInput ?? 0) + (second.CachedInput ?? 0) : null,
            first.CacheWrite is not null || second.CacheWrite is not null ? (first.CacheWrite ?? 0) + (second.CacheWrite ?? 0) : null,
            first.ReasoningOutput is not null || second.ReasoningOutput is not null ? (first.ReasoningOutput ?? 0) + (second.ReasoningOutput ?? 0) : null);
        RequestCost? cost = null;
        if (first.Cost is { } a && second.Cost is { } b && a.Currency == b.Currency && a.Reported == b.Reported)
        {
            cost = new(a.Currency, a.Total + b.Total, a.Reported,
                a.Cache is not null || b.Cache is not null ? (a.Cache ?? 0) + (b.Cache ?? 0) : null);
        }
        else if (rates is not null)
        {
            cost = rates.Estimate(combined);
        }
        return combined with { Cost = cost };
    }
}
#pragma warning restore OPENAI001
