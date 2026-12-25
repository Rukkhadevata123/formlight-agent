using System.Net;
using System.Text;
using System.Text.Json;
using Formlight.Agent.Models;

namespace Formlight.Agent.Checks.Fixtures;

// Pause at an exact request boundary. Disposing the desk cancels the wait even if an assertion fails.
internal sealed class ResponseGate(int index = 0)
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task BeforeResponse(int current, CancellationToken token)
    {
        if (current != index)
            return Task.CompletedTask;
        _ready.SetResult();
        return _release.Task.WaitAsync(token);
    }

    internal Task WaitAsync(CancellationToken token)
    {
        return _ready.Task.WaitAsync(TimeSpan.FromSeconds(6), token);
    }

    internal void Release()
    {
        _release.TrySetResult();
    }
}

// Only the model endpoint is simulated. Use the SDK's real request serializer and SSE reader.
internal sealed class ResponseFixture(params string[] streams) : HttpMessageHandler
{
    internal List<JsonElement> Requests { get; } = [];
    internal Func<HttpContent>? StreamingContent { get; init; }
    internal Func<JsonElement, string>? Respond { get; init; }
    internal Func<string, string>? DirectoryPage { get; init; }
    internal Func<int, CancellationToken, Task>? BeforeResponse { get; init; }
    internal Func<int, HttpResponseMessage?>? Refuse { get; init; }
    internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? Web { get; init; }
    internal Uri Endpoint { get; init; } = new("https://provider.invalid/api/responses");
    internal string Credential { get; set; } = "dummy-fixture";
    internal HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (Web is not null && request.RequestUri?.Host == "api.deepseek.com")
            return await Web(request, token);
        Expect(request.Headers.Authorization?.ToString() == $"Bearer {Credential}", "Wrong model credential.");
        if (request.Method == HttpMethod.Get)
        {
            var url = request.RequestUri!;
            Expect(url.GetLeftPart(UriPartial.Path) == new Uri(Endpoint, "models").AbsoluteUri && DirectoryPage is not null,
                "Unexpected model listing.");
            return new(HttpStatusCode.OK) { Content = new StringContent(DirectoryPage!(url.Query), Encoding.UTF8, "application/json") };
        }
        Expect(request.RequestUri == Endpoint, "Wrong endpoint.");
        var body = await request.Content!.ReadAsStringAsync(token);
        Expect(!body.Contains(Credential, StringComparison.Ordinal), "Credential in model request body.");
        var payload = JsonElement.Parse(body);
        int index;
        lock (Requests)
        {
            index = Requests.Count;
            Requests.Add(payload);
        }
        Expect(StreamingContent is not null || Respond is not null || index < streams.Length, "Unexpected request or retry.");
        if (BeforeResponse is not null)
            await BeforeResponse(index, token);
        return Refuse?.Invoke(index) ?? new HttpResponseMessage(Status)
        {
            Content = StreamingContent?.Invoke() ?? new StringContent(Respond?.Invoke(payload) ?? streams[index], Encoding.UTF8,
                Status == HttpStatusCode.OK ? "text/event-stream" : "application/json")
        };
    }

    internal static ResponsesModelClient Client(HttpClient http, int maxInputTokens = TokenLimits.DefaultInput,
        int maxOutputTokens = TokenLimits.MaxOutput, string model = "fixture")
    {
        return new(http, new("https://provider.invalid/api"), "dummy-fixture", model, maxOutputTokens, maxInputTokens: maxInputTokens);
    }

    internal static IEnumerable<string> InputWithoutBudget(JsonElement request)
    {
        return request.GetProperty("input").EnumerateArray().SkipLast(1).Select(item => item.GetRawText());
    }

    internal static string Guidance(JsonElement request)
    {
        var last = request.GetProperty("input").EnumerateArray().Last();
        Expect(last.GetProperty("role").ValueEquals("developer"), "Expected a single transient budget message at the tail.");
        return last.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    internal static string LastOutput(JsonElement input)
    {
        return input.EnumerateArray().Last(i => i.TryGetProperty("output", out _)).GetProperty("output").GetString()!;
    }

    internal static string CommitPreview(JsonElement input)
    {
        var output = LastOutput(input);
        var id = JsonElement.Parse(output).GetProperty("callId").GetGuid();
        return ToolStream("commit", "commit_patch", JsonSerializer.Serialize(new { preview_id = id }));
    }

    internal static string ToolStream(string id, string name, string arguments)
    {
        var item = Function(id, name, arguments);
        return Start(0, id, name) + Finish(0, item) + Completed(item);
    }

    internal static string Event(object value)
    {
        var json = JsonSerializer.SerializeToElement(value);
        return $"event: {json.GetProperty("type").GetString()}\ndata: {json.GetRawText()}\n\n";
    }

    internal static object Function(string id, string name, string arguments)
    {
        return new { type = "function_call", id = $"item_{id}", call_id = id, name, arguments };
    }

    internal static string Start(int index, string id, string name = "read_file")
    {
        return Event(new { type = "response.output_item.added", output_index = index, item = Function(id, name, "") });
    }

    internal static string Fragment(int index, string id, string text)
    {
        return Event(new
        {
            type = "response.function_call_arguments.delta",
            output_index = index,
            item_id = $"item_{id}",
            delta = text
        });
    }

    internal static string Finish(int index, object item)
    {
        return Event(new { type = "response.output_item.done", output_index = index, item });
    }

    internal static string Completed(params object[] output)
    {
        return Event(new
        {
            type = "response.completed",
            response = new
            {
                status = "completed",
                output,
                usage = new { input_tokens = 23, output_tokens = 7, total_tokens = 30 }
            }
        });
    }

    internal static object AssistantMessage(string text, string id = "message")
    {
        return new
        {
            type = "message",
            id,
            role = "assistant",
            content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } }
        };
    }

    internal static object ReasoningItem(string id, string encryptedContent, string summary)
    {
        return new
        {
            type = "reasoning",
            id,
            encrypted_content = encryptedContent,
            summary = new[] { new { type = "summary_text", text = summary } }
        };
    }

    internal static string Answer(string text)
    {
        return UsageAnswer(new { input_tokens = 23, output_tokens = 7, total_tokens = 30 }, text);
    }

    internal static string UsageAnswer(object usage, string text = "OK")
    {
        var message = AssistantMessage(text);
        return Event(new { type = "response.output_text.delta", delta = text }) + Event(new
        {
            type = "response.completed",
            response = new { status = "completed", output = new[] { message }, usage }
        });
    }
}
