using System.Net;
using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ResponsesChecks
{
    internal static async Task AskWithWorkspace(string miniConfig, CancellationToken token)
    {
        var root = Path.GetDirectoryName(miniConfig)!;
        var settings = Path.Combine(root, "model.json");
        var apiKeyFile = "arbitrary-file.secret";
        File.WriteAllText(Path.Combine(root, apiKeyFile), "dummy-fixture\n");
        File.WriteAllText(settings, JsonSerializer.Serialize(new
        {
            protocol = "responses",
            endpoint = "https://provider.invalid/api",
            model = "test-choice",
            apiKeyFile,
            maxRequests = 3
        }));
        var lookup = Function("f", "read_file", """{"path":"guide.txt","start_line":2,"end_line":2}""");
        var shell = Function("s", "bash", """{"command":"cat notes.txt"}""");
        var stream = Start(0, "f") + Finish(0, lookup) + Start(1, "s", "bash") + Finish(1, shell) + Completed(lookup, shell);
        var fixture = new ResponseFixture(stream, Answer("guide.txt:2"));
        using var http = new HttpClient(fixture);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await new AskCommand(http).RunAsync(
            ["ask", "--project", "alpha", "--workspace", "main", "--minimcp-config", miniConfig,
                "--settings", settings, "Find the guide."], output, error, token);
        var trace = error.ToString();
        Expect(code == 0 && output.ToString().Trim() == "guide.txt:2" &&
            trace.Contains("Tokens 46 in, 14 out", StringComparison.Ordinal) &&
            trace.Contains("bash Completed", StringComparison.Ordinal) &&
            !trace.Contains("dummy-fixture", StringComparison.Ordinal), $"CLI answer or usage lost: {trace}");
        var first = fixture.Requests[0];
        Expect(first.GetProperty("model").GetString() == "test-choice" &&
            first.GetProperty("tools")[1].GetProperty("parameters").GetProperty("required")[0].GetString() == "command",
            "Wrong model or Bash schema.");
        var input = fixture.Requests[1].GetProperty("input");
        var file = JsonElement.Parse(input[3].GetProperty("output").GetString()!);
        var command = JsonElement.Parse(input[4].GetProperty("output").GetString()!);
        Expect(file.GetProperty("data").GetProperty("content").GetString() == "甲\r\n" &&
            command.GetProperty("data").GetProperty("stdout").GetString() == "notes 甲" &&
            !input.GetRawText().Contains("session_id", StringComparison.Ordinal), "Missing workspace evidence or leaked binding.");
    }

    private const string ReadFirst = """{"path":"first"}""";

    private static AgentLoop Loop(HttpClient http, RecordingReader reader, string model = "fixture", int maxRequests = 8)
    {
        var client = new ResponsesModelClient(http, new Uri("https://provider.invalid/api"), "dummy-fixture",
            model, 512, "none");
        return new AgentLoop(client, [reader], maxRequests);
    }

    internal static async Task FinalRequestIsAnswerOnly()
    {
        var call = Function("a", "read_file", ReadFirst);
        var tools = Start(0, "a") + Finish(0, call) + Completed(call);
        var markup = Answer("\n<｜｜DSML｜｜ calls>\n<｜｜DSML｜｜ invoke name=\"bash\">");
        var answer = Answer("Done.");
        foreach (var response in new[] { markup, tools, answer })
        {
            var reader = new RecordingReader();
            var fixture = new ResponseFixture(tools, response);
            using var http = new HttpClient(fixture);
            var turn = await Loop(http, reader, maxRequests: 2).RunAsync("question");
            Expect(reader.Started is ["first"] && turn.Status == (response == answer ? TurnStatus.Completed : TurnStatus.InvalidResponse),
                "A final tool call was executed or its markup passed off as the answer.");
            var summary = fixture.Requests[1];
            Expect(!summary.TryGetProperty("tools", out var advertised) || advertised.GetArrayLength() == 0,
                "Tools exposed during final summary.");
            var input = summary.GetProperty("input");
            Expect(input.GetArrayLength() == 1 && input[0].GetProperty("role").GetString() == "user" &&
                input.GetRawText().Contains("question", StringComparison.Ordinal) && input.GetRawText().Contains("alpha", StringComparison.Ordinal),
                "Summary must contain the original question and evidence without a live tool history.");
        }
    }

    internal static async Task ResponsesRoundTrip()
    {
        var one = Function("a", "read_file", ReadFirst);
        var two = Function("b", "read_file", """{"path":"missing"}""");
        var reasoning = new
        {
            type = "reasoning",
            id = "private",
            summary = Array.Empty<object>(),
            content = new[] { new { type = "reasoning_text", text = "fixture-only-state" } }
        };
        var first = Start(1, "a") + Fragment(1, "a", """{"path":""") + Start(2, "b")
            + Fragment(2, "b", """{"path":"missing"}""") + Finish(2, two)
            + Fragment(1, "a", "\"first\"}") + Finish(1, one) + Completed(reasoning, one, two);
        var last = Function("c", "read_file", """{"path":"last"}""");
        var second = Start(0, "c") + Finish(0, last) + Completed(last);
        var fixture = new ResponseFixture(first, second, Answer("查阅完成。"), Answer("Independent."));
        using var http = new HttpClient(fixture);
        var reader = new RecordingReader();
        var loop = Loop(http, reader, "chosen-model");
        var turn = await loop.RunAsync("question");
        Expect(turn.Status == TurnStatus.Completed && turn.RequestNumber == 3, $"Responses: {turn.Status} {turn.Error}");
        Expect(turn.Steps[^1].Text == "查阅完成。" && turn.Steps.All(s => s.Usage == new TokenUsage(23, 7)), "Lost text or usage.");
        Expect(reader.Started is ["first", "missing", "last"], "Out-of-order calls or retry.");
        Expect(!JsonSerializer.Serialize(turn).Contains("fixture-only-state", StringComparison.Ordinal), "Leaked private state.");

        var initial = fixture.Requests[0];
        Expect(initial.GetProperty("model").GetString() == "chosen-model" && initial.GetProperty("stream").GetBoolean()
            && initial.GetProperty("max_output_tokens").GetInt32() == 512 &&
            initial.GetProperty("reasoning").GetProperty("effort").GetString() == "none", "Configuration lost.");
        var schema = initial.GetProperty("tools")[0].GetProperty("parameters");
        Expect(schema.GetProperty("type").GetString() == "object" && schema.GetProperty("required")[0].GetString() == "path" &&
            schema.GetProperty("properties").TryGetProperty("start_line", out _) &&
            !schema.GetProperty("additionalProperties").GetBoolean(), "Schema does not match binding.");
        var input = fixture.Requests[2].GetProperty("input");
        Expect(input.GetArrayLength() == 8 && input[1].GetProperty("content")[0].GetProperty("text").GetString() == "fixture-only-state",
            "Provider continuation lost or duplicated.");
        foreach (var (index, id, result) in new[] { (4, "a", "alpha\n第二行\nomega"), (5, "b", "File not found: missing"), (7, "c", "third result") })
        {
            var item = input[index];
            Expect(item.GetProperty("type").GetString() == "function_call_output" &&
                item.GetProperty("call_id").GetString() == id && item.GetProperty("output").GetString() == result,
                "Incorrect call_id or tool output.");
        }
        var next = await loop.RunAsync("new question");
        Expect(next.Status == TurnStatus.Completed && fixture.Requests[3].GetProperty("input").GetArrayLength() == 1,
            "A new turn inherited provider state.");
    }

    internal static async Task ResponsesStopBeforeDispatch()
    {
        var call = Function("a", "read_file", ReadFirst);
        var ready = Start(0, "a") + Fragment(0, "a", ReadFirst) + Finish(0, call);
        var other = Function("b", "read_file", ReadFirst);
        foreach (var stream in new[]
        {
            ready,
            ready + Event(new { type = "response.incomplete", response = new { status = "incomplete" } }),
            ready + Event(new { type = "response.failed", response = new { status = "failed" } }),
            ready + Completed(other),
            ready + Completed(call) + Completed(call),
            ready + Event(new { type = "response.completed" }),
            ready + Event(new { type = "response.output_text.delta", delta = "<｜｜DSML｜｜ calls>" }) + Completed(call),
            Start(0, "a") + Fragment(0, "b", ReadFirst) + Finish(0, call) + Completed(call),
            Start(0, "a") + Fragment(0, "a", "{}") + Finish(0, call) + Completed(call),
            ready + "event: response.completed\ndata: {invalid}\n\n"
        })
        {
            var reader = new RecordingReader();
            using var http = new HttpClient(new ResponseFixture(stream));
            var turn = await Loop(http, reader).RunAsync("question");
            Expect(turn.Status is TurnStatus.Interrupted or TurnStatus.InvalidResponse && reader.Started.Count == 0,
                "Malformed or incomplete response allowed dispatch.");
        }
        var failure = new ResponseFixture("""{"error":{"message":"secret-in-body"}}""") { Status = HttpStatusCode.TooManyRequests };
        using var failedHttp = new HttpClient(failure);
        var failed = await Loop(failedHttp, new RecordingReader()).RunAsync("question");
        Expect(failure.Requests.Count == 1 && failed.Status == TurnStatus.Interrupted &&
            failed.Error == "Model request failed (HTTP 429).", $"Retry or unsafe diagnostic: {failed.Error}");
    }

    internal static async Task ResponsesBounds()
    {
        var fixture = new ResponseFixture();
        using var http = new HttpClient(fixture);
        var agent = Loop(http, new RecordingReader());
        var excess = await agent.RunAsync(new string('x', 96 * 1024 + 1));
        Expect(excess.Status == TurnStatus.InvalidResponse && fixture.Requests.Count == 0,
            "Oversized context reached the model endpoint.");
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var cancelled = await agent.RunAsync("question", stop.Token);
        Expect(cancelled.Status == TurnStatus.Cancelled && fixture.Requests.Count == 0, "Request sent after cancellation.");
        try
        {
            _ = new ResponsesModelClient(http, new Uri("http://provider.invalid"), "dummy", "test", 512);
            throw new InvalidOperationException("Plain HTTP accepted a model credential.");
        }
        catch (ArgumentException error) when (error.ParamName == "endpoint")
        {
            // Only the separate, local MCP connection uses unencrypted loopback HTTP.
        }
    }
}
