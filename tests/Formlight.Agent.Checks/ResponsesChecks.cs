using System.Net;
using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ResponsesChecks
{
    internal static async Task AskWithWorkspace(string root, string[] selection, CancellationToken token)
    {
        var settings = Path.Combine(root, "model.json");
        var apiKeyFile = "arbitrary-file.secret";
        File.WriteAllText(Path.Combine(root, apiKeyFile), "dummy-fixture\n");
        File.WriteAllText(settings, ProfileJson(new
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
            ["ask", .. selection, "--settings", settings, "--file", "guide.txt:1", "Find the guide."], output, error, token);
        var trace = error.ToString();
        Expect(code == 0 && output.ToString().Trim() == "guide.txt:2" &&
            trace.Contains("Tokens 46 in, 14 out", StringComparison.Ordinal) &&
            trace.Contains("bash Completed", StringComparison.Ordinal) &&
            !trace.Contains("dummy-fixture", StringComparison.Ordinal), $"CLI answer or usage lost: {trace}");
        var first = fixture.Requests[0];
        var tools = first.GetProperty("tools").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        Expect(first.GetProperty("model").GetString() == "test-choice" && tools.Keys.SequenceEqual([.. WorkspaceFixture.AskTools, .. WorkspaceFixture.HistoryTools]) &&
            tools["bash"].GetProperty("parameters").GetProperty("required")[0].ValueEquals("command") &&
            tools["search_text"].GetProperty("parameters").GetProperty("required")[0].ValueEquals("query") &&
            first.GetProperty("input").GetRawText().Contains("guide.txt:1", StringComparison.Ordinal),
            "Wrong model, source reference or workspace tool schema.");
        var input = fixture.Requests[1].GetProperty("input");
        var outputs = input.EnumerateArray().Where(i => i.TryGetProperty("output", out _))
            .ToDictionary(i => i.GetProperty("call_id").GetString()!, i => JsonElement.Parse(i.GetProperty("output").GetString()!));
        var file = outputs["f"];
        var command = outputs["s"];
        Expect(file.GetProperty("data").GetProperty("content").GetString() == "甲\r\n" &&
            command.GetProperty("data").GetProperty("stdout").GetString() == "notes 甲" &&
            !input.GetRawText().Contains("session_id", StringComparison.Ordinal), "Missing workspace evidence or leaked binding.");
    }

    private const string ReadFirst = """{"path":"first"}""";

    private static AgentLoop Loop(HttpClient http, RecordingReader reader, string model = "fixture", int maxRequests = 8,
        bool record = false)
    {
        var client = new ResponsesModelClient(http, new Uri("https://provider.invalid/api"), "dummy-fixture",
            model, 512, "none");
        return new AgentLoop(client, [reader], maxRequests, record: record);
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
            Expect(input.GetArrayLength() == 3 && input[1].GetProperty("role").ValueEquals("user") && input[0].GetProperty("role").GetString() == "user" &&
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
        var loop = Loop(http, reader, "chosen-model", record: true);
        var turn = await loop.RunAsync("question");
        Expect(turn.Status == TurnStatus.Completed && turn.RequestNumber == 3, $"Responses: {turn.Status} {turn.Error}");
        Expect(turn.Steps[^1].Text == "查阅完成。" && turn.Steps.All(s => s.Usage == new TokenUsage(23, 7)), "Lost text or usage.");
        Expect(reader.Started is ["first", "missing", "last"], "Out-of-order calls or retry.");
        Expect(!JsonSerializer.Serialize(turn).Contains("fixture-only-state", StringComparison.Ordinal), "Leaked private state.");

        var initial = fixture.Requests[0];
        var capture = turn.Recording ?? throw new InvalidOperationException("Missing opt-in recording.");
        Expect(capture.Requests[0].Events.Select(e => e.Slot).SequenceEqual([1, 1, 2, 2, 2, 1, 1, 0, 1, 2]) &&
            capture.Requests[0].Replay(turn.Steps[0]) == "Matched", "Lost interleaved argument fragments.");
        var swapped = turn.Steps[0] with { Exchanges = [.. turn.Steps[0].Exchanges.Reverse()] };
        Expect(capture.Requests[0].Replay(swapped) == "Mismatch", "Swapped read results were accepted.");
        // Compare the same serialized fields in two layouts. Only the service can measure a cache hit.
        static string Layout(JsonElement body, bool tail)
        {
            var stable = body.GetProperty("instructions").GetString()!;
            var budget = Guidance(body);
            var context = body.GetProperty("tools").GetRawText() + string.Concat(InputWithoutBudget(body));
            return tail ? stable + context + budget : stable + budget + context;
        }
        int Shared(bool tail)
        {
            return Layout(initial, tail).AsSpan().CommonPrefixLength(Layout(fixture.Requests[1], tail));
        }
        Expect(Shared(true) > Shared(false), "Moving the budget behind stable context should preserve a longer common prefix.");
        Console.WriteLine($"Comparable prefix (UTF-16): budget first {Shared(false)}, budget last {Shared(true)}.");
        foreach (var (i, body) in fixture.Requests.Index())
        {
            var prepared = turn.Diagnostics!.Requests[i].Input!;
            var items = body.GetProperty("input").EnumerateArray().ToArray();
            var excerpts = capture.Requests[i].Excerpts;
            Expect(body.GetProperty("instructions").GetString() == initial.GetProperty("instructions").GetString() &&
                body.GetProperty("tools").GetRawText() == initial.GetProperty("tools").GetRawText() &&
                items[0].GetRawText() == initial.GetProperty("input")[0].GetRawText() &&
                items.Count(v => v.TryGetProperty("role", out var role) && role.ValueEquals("developer")) == 1 &&
                Guidance(body).StartsWith($"Request {i + 1}.", StringComparison.Ordinal),
                "The static prefix changed or a previous budget was replayed.");
            Expect(prepared.EstimatedTokens == prepared.Parts.Sum(p => p.Tokens) &&
                prepared.Parts.Length == items.Length + 2 && prepared.Excerpts.IsEmpty &&
                excerpts.Single(e => prepared.Parts[e.Index].Source == InputSource.Budget).Text == Guidance(body) &&
                excerpts.Single(e => prepared.Parts[e.Index].Source == InputSource.Instructions).Text == body.GetProperty("instructions").GetString() &&
                excerpts.All(e => prepared.Parts[e.Index].Source is not (InputSource.Private or InputSource.Continuation)),
                "Recording or accounting differs from the SDK request.");
            if (i > 0)
                Expect(prepared.Parts.Any(p => p.Source == InputSource.Private && p.Tokens > 0), "Private items must still count.");
        }
        Expect(initial.GetProperty("model").GetString() == "chosen-model" && initial.GetProperty("stream").GetBoolean()
            && initial.GetProperty("max_output_tokens").GetInt32() == 512 &&
            initial.GetProperty("reasoning").GetProperty("effort").GetString() == "none", "Configuration lost.");
        var schema = initial.GetProperty("tools")[0].GetProperty("parameters");
        Expect(schema.GetProperty("type").GetString() == "object" && schema.GetProperty("required")[0].GetString() == "path" &&
            schema.GetProperty("properties").TryGetProperty("start_line", out _) &&
            !schema.GetProperty("additionalProperties").GetBoolean(), "Schema does not match binding.");
        var input = fixture.Requests[2].GetProperty("input");
        Expect(input.GetArrayLength() == 9 && input[1].GetProperty("content")[0].GetProperty("text").GetString() == "fixture-only-state",
            "Provider continuation lost or duplicated.");
        foreach (var (index, id, result) in new[] { (4, "a", "alpha\n第二行\nomega"), (5, "b", "File not found: missing"), (7, "c", "third result") })
        {
            var item = input[index];
            Expect(item.GetProperty("type").GetString() == "function_call_output" &&
                item.GetProperty("call_id").GetString() == id && item.GetProperty("output").GetString() == result,
                "Incorrect call_id or tool output.");
        }
        var next = await loop.RunAsync("new question");
        Expect(next.Status == TurnStatus.Completed && fixture.Requests[3].GetProperty("input").GetArrayLength() == 2,
            "A new turn inherited provider state.");

        await CompareContinuationAsync(first, second, fixture, turn);
    }

    // Recording inspects the full SDK payload. Ordinary continuation can reuse counts for unchanged items.
    private static async Task CompareContinuationAsync(string first, string second, ResponseFixture fixture, TurnResult turn)
    {
        var live = new ResponseFixture(first, second, Answer("查阅完成。"));
        using var liveHttp = new HttpClient(live);
        var plain = await Loop(liveHttp, new RecordingReader(), "chosen-model").RunAsync("question");
        Expect(plain.Status == TurnStatus.Completed && live.Requests.Count == 3, "Ordinary continuation failed.");
        foreach (var (i, body) in live.Requests.Index())
        {
            var measured = plain.Diagnostics!.Requests[i].Input!;
            var recorded = turn.Diagnostics!.Requests[i].Input!;
            Expect(InputWithoutBudget(body).SequenceEqual(InputWithoutBudget(fixture.Requests[i])) &&
                measured.ToolOutputs == recorded.ToolOutputs && measured.EstimatedTokens == measured.Parts.Sum(p => p.Tokens) &&
                measured.Parts.Where(p => p.Source != InputSource.Budget)
                    .SequenceEqual(recorded.Parts.Where(p => p.Source != InputSource.Budget)),
                "Continuation changed the payload or its per-item accounting.");
        }
    }

    internal static async Task RequestMeasurements()
    {
        var message = new
        {
            type = "message",
            id = "m",
            role = "assistant",
            content = new[] { new { type = "output_text", text = "Answer.", annotations = Array.Empty<object>() } }
        };
        var summary = new
        {
            type = "reasoning",
            id = "rs",
            encrypted_content = "secret-continuation",
            summary = new[] { new { type = "summary_text", text = "Summary." } }
        };
        var stream = Event(new { type = "response.reasoning_text.delta", item_id = "rs", output_index = 0, content_index = 0, delta = "Public " }) +
            Event(new { type = "response.reasoning_text.delta", item_id = "rs", output_index = 0, content_index = 0, delta = "dummy-fixture" }) +
            Event(new { type = "response.output_text.delta", delta = "Answer." }) + Event(new
            {
                type = "response.completed",
                response = new
                {
                    status = "completed",
                    reasoning = new { effort = "low" },
                    output = new object[] { summary, message },
                    usage = new
                    {
                        input_tokens = 245,
                        input_tokens_details = new { cached_tokens = 170 },
                        output_tokens = 71,
                        output_tokens_details = new { reasoning_tokens = 48 },
                        total_tokens = 316
                    }
                }
            });
        var fixture = new ResponseFixture(ToolStream("first", "read_file", ReadFirst), stream);
        using var http = new HttpClient(fixture);
        var result = await Loop(http, new RecordingReader(), "chosen-model").RunAsync("Inspect");
        Expect(result.Status == TurnStatus.Completed && result.Diagnostics is { DurationMs: >= 0, Requests.Length: 2 },
            $"Missing diagnostics: {result.Error}");
        var requests = result.Diagnostics!.Requests;
        Expect(requests[0] is { FirstProgressMs: >= 0, FirstTextMs: null, Report.Effort: null, Input.ToolOutputs: 0, Input.Tools: > 0, Input.Instructions: > 0 } &&
            result.Steps[0].Exchanges is [{ DurationMs: >= 0 }], "Missing tool timing or a false provider echo.");
        Expect(requests[1] is
        {
            FirstProgressMs: >= 0, FirstTextMs: >= 0, DurationMs: >= 0, Input.ToolOutputs: > 0, Input.OutputLimit: 512,
            Input.Effort: "none", Report: { Effort: "low", Summary: "Summary.", PublicText: "Public [redacted]" }
        } &&
            result.Steps[1].Usage is { CachedInput: 170, ReasoningOutput: 48, CacheWrite: null } &&
            result.TotalUsage() == (268, 78), "Lost reasoning, usage, counts or independent effort fields.");
        Expect(!JsonSerializer.Serialize(result).Contains("secret-continuation", StringComparison.Ordinal),
            "Exposed opaque reasoning details.");
        foreach (var (index, body) in fixture.Requests.Index())
        {
            Expect(requests[index].Input!.Effort == body.GetProperty("reasoning").GetProperty("effort").GetString(),
                "Displayed effort differs from the outgoing HTTP body.");
        }
    }

    internal static async Task ChangedDiffIsEvidence(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var path = Path.Combine(files.First, "changed.txt");
        File.WriteAllText(path, "before\n");
        var index = 0;
        var fixture = new ResponseFixture
        {
            Respond = request =>
            {
                switch (++index)
                {
                    case 1:
                        const string patch = "*** Begin Patch\n*** Delete File: changed.txt\n*** End Patch";
                        return ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch }));
                    case 2:
                        File.WriteAllText(path, "after\n");
                        return CommitPreview(request.GetProperty("input"));
                    default:
                        return Answer("Done");
                }
            }
        };
        using var http = new HttpClient(fixture);
        var client = Client(http);
        var result = await new AgentLoop(client, WorkspaceTools.Create(session, true), 3).RunAsync("Inspect", token);
        Expect(result.Status == TurnStatus.Completed && File.Exists(path) && File.ReadAllText(path) == "after\n" &&
            result.Steps[1].Exchanges.Single().Result.Status == ToolStatus.Failed,
            "An earlier preview deleted a subsequent edit.");
        var evidence = fixture.Requests[2].GetProperty("input").GetRawText();
        Expect(evidence.Contains("Conflict", StringComparison.Ordinal) && !evidence.Contains("diffMatchesPreview", StringComparison.Ordinal),
            "The conflict must reach the model as uncommitted evidence.");
    }

    internal static async Task LargePatchSummary(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        const string file = "large-change.txt";
        var line = string.Concat(Enumerable.Repeat("abc123 + large body ", 6000));
        var patch = $"*** Begin Patch\n*** Add File: {file}\n+{line}\n*** End Patch";
        var fixture = new ResponseFixture(ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch })),
            Answer("Preview only."));
        using var http = new HttpClient(fixture);
        var client = Client(http, maxInputTokens: 4096);
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        using var turn = store.Begin(session.Target, "Preview.", editing: true);
        var result = await new AgentLoop(client, WorkspaceTools.Create(session, true), 2, record: true).RunAsync(turn, token);
        Expect(result.Status == TurnStatus.Completed && fixture.Requests.Count == 2, $"Summary over budget: {result.Error}");
        var summary = fixture.Requests[1].GetProperty("input").GetRawText();
        var saved = store.Latest().Single().Result.Steps[0].Exchanges.Single();
        var ranges = result.VisibleDiff(saved.Result.OutputId!.Value, 2);
        var original = JsonElement.Parse(saved.Result.Content).GetProperty("data").GetProperty("diff").GetString()!;
        Expect(ranges is [{ Start: 0 }, _] && ranges[0].End > 0 && ranges[0].End < ranges[1].Start &&
            ranges[1].End == original.Length && ranges[1].Start < original.Length &&
            result.Diagnostics!.Requests[1].Input!.Parts.Any(p => p.Source == InputSource.Evidence &&
            p.Note?.Contains("省略补丁正文", StringComparison.Ordinal) == true &&
            p.Note.Contains($"diff[{ranges[0].End}..{ranges[1].Start})", StringComparison.Ordinal)),
            "Missing summary omission boundaries.");
        Expect(summary.Contains("patchOmitted", StringComparison.Ordinal) && summary.Contains(file, StringComparison.Ordinal)
            && !summary.Contains("*** Begin Patch", StringComparison.Ordinal) && !File.Exists(Path.Combine(files.First, file))
            && JsonElement.Parse(saved.Call.Arguments).GetProperty("patch").GetString() == patch
            && saved.Result.Content.Length > line.Length, "Lost preview evidence or trimmed local audit data.");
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
        Expect(failure.Requests.Count == 1 && failed.Status == TurnStatus.Interrupted && failed.StopReason == StopReason.RateLimited &&
            failed.Error == "Model request failed (HTTP 429).", $"Retry or unsafe diagnostic: {failed.Error}");
    }

    internal static async Task RateLimit(CancellationToken token)
    {
        var limits = new TimeLimits { MaxRateLimitWaitSeconds = 5 };
        var clock = new ManualClock();
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(new("sample", "main", null, null, "test"), "Inspect.");
        var fixture = new ResponseFixture(ToolStream("a", "read_file", ReadFirst), "",
            ToolStream("b", "read_file", """{"path":"last"}"""), Answer("Done."))
        {
            Refuse = index => index == 1 ? Limited(3) : null
        };
        using var http = new HttpClient(fixture);
        var reader = new RecordingReader();
        var loop = new AgentLoop(Client(http), [reader], 4, limits, clock, record: true);
        loop.Activity += stage =>
        {
            if (stage is { Number: 1, Phase: RequestPhase.Executing })
                Expect(turn.Steer(turn.Snapshot.TurnId, "before-refusal"), "Could not steer the next request.");
            if (stage.Phase == RequestPhase.RetryWait)
            {
                Expect(turn.Steer(turn.Snapshot.TurnId, "during-wait"), "Steering locked while waiting.");
                clock.Advance(3);
            }
        };
        await loop.RunAsync(turn, token);
        var saved = store.Latest().Single();
        var result = saved.Result;
        Expect(result is { Status: TurnStatus.Completed, RequestNumber: 4, Steps.Length: 3 } &&
            result.Diagnostics?.Retry is { AfterRequest: 2, DelaySeconds: 3, WaitedMs: 3000 } &&
            fixture.Requests.Count == 4 && reader.Started is ["first", "last"] &&
            !fixture.Requests[3].TryGetProperty("tools", out _) && result.StepFor(2) is null &&
            result.StepFor(3)?.Exchanges.Single().Call.Id == "b" && result.RequestForStep(2) == 4,
            $"Rate limit lost tool pairing or spent the reserved answer: {result.Status} {result.Error}.");
        var retry = fixture.Requests[2].GetProperty("input").GetRawText();
        Expect(saved.Instructions is [{ RequestNumber: 3 }, { RequestNumber: 3 }] &&
            retry.Contains("before-refusal", StringComparison.Ordinal) && retry.Contains("during-wait", StringComparison.Ordinal) &&
            LastOutput(fixture.Requests[2].GetProperty("input")).Contains("alpha", StringComparison.Ordinal) &&
            result.Diagnostics!.Requests[1] is { HttpStatus: 429, Dispatched: 0, Usage: null } &&
            result.SummarizeUsage() is { ReportCount: 3, Total: null } && result.UsageAt(2) is null &&
            result.Recording!.Requests[2].Replay(result.StepFor(3)) == "Matched",
            "Retry lost a correction or receipt, or attributed a reply to a refused request.");

        foreach (var (budget, wait, cancel, count) in new[] { (2, 1, false, 1), (5, 6, false, 1), (5, 1, true, 1), (5, 1, false, 2) })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var refused = new ResponseFixture("", "") { Refuse = _ => Limited(wait) };
            using var service = new HttpClient(refused);
            var attempt = new AgentLoop(Client(service), [], budget, limits, clock);
            attempt.Activity += stage =>
            {
                if (stage.Phase != RequestPhase.RetryWait)
                    return;
                if (cancel)
                    stop.Cancel();
                else
                    clock.Advance(wait);
            };
            var ended = await attempt.RunAsync("Wait.", stop.Token);
            Expect(ended.StopReason == (cancel ? StopReason.User : StopReason.RateLimited) && refused.Requests.Count == count &&
                ended.RequestNumber == count && ended.Steps.IsEmpty, "Retried beyond time, cancellation or request bounds.");
        }

        static HttpResponseMessage Limited(int seconds)
        {
            return new(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("{}"),
                Headers = { RetryAfter = new(TimeSpan.FromSeconds(seconds)) }
            };
        }
    }

    internal static async Task IncompleteAnswer()
    {
        const string partial = "## 模块\n\n1. 已读取\n\n未完";
        var draft = Event(new { type = "response.output_text.delta", delta = partial });
        var failedEvent = Event(new
        {
            type = "response.failed",
            response = new
            {
                status = "failed",
                usage = new { input_tokens = 41, output_tokens = 3, total_tokens = 44 },
                error = new { code = "server_error", message = "private upstream details" }
            }
        });
        foreach (var ending in new[] { "", failedEvent })
        {
            using var streamHttp = new HttpClient(new ResponseFixture(draft + ending));
            var stopped = await Loop(streamHttp, new RecordingReader()).RunAsync("Summarize.");
            Expect(stopped.Status == TurnStatus.Interrupted && stopped.Partial?.Text == partial &&
                stopped.StopReason == (ending == "" ? StopReason.IncompleteStream : StopReason.ProviderFailure) &&
                (ending == "" ? stopped.TotalUsage() is null : stopped.TotalUsage() == (41L, 3L)) &&
                stopped.Error?.Contains("private upstream", StringComparison.Ordinal) != true,
                $"Lost partial response, failure type or known usage: {stopped.Status} {stopped.StopReason}.");
        }
        var call = Function("a", "read_file", ReadFirst);
        var stop = Event(new
        {
            type = "response.incomplete",
            response = new
            {
                status = "incomplete",
                incomplete_details = new { reason = "max_output_tokens" },
                usage = new { input_tokens = 55, output_tokens = 512, total_tokens = 567 },
                output = new[] { new { type = "message", id = "partial", role = "assistant",
                    content = new[] { new { type = "output_text", text = partial, annotations = Array.Empty<object>() } } } }
            }
        });
        var delta = Event(new { type = "response.output_text.delta", delta = partial });
        foreach (var prefix in new[] { "", delta, delta + Start(0, "a") + Finish(0, call) })
        {
            var fixture = new ResponseFixture(prefix + stop);
            using var http = new HttpClient(fixture);
            var reader = new RecordingReader();
            var result = await Loop(http, reader).RunAsync("Summarize.");
            Expect(result is { Status: TurnStatus.Interrupted, StopReason: StopReason.IncompleteResponse, Steps.IsEmpty: true } &&
                result.Error!.Contains("max_output_tokens", StringComparison.Ordinal) &&
                result.Partial is { Text: partial, Reason: "max_output_tokens", MaxOutputTokens: 512 } &&
                result.TotalUsage() == (55L, 512L),
                $"Lost partial answer or stop reason: {result.Status} {result.Error}");
            Expect(fixture.Requests.Count == 1 && reader.Started.Count == 0, "Incomplete response authorized a tool or retry.");
            Expect(result.Diagnostics?.Requests is [{ Input.OutputLimit: 512, DurationMs: >= 0, Report.Effort: null }],
                "Incomplete response lost its request measurements.");
        }
    }

    internal static async Task ResponsesBounds()
    {
        var fixture = new ResponseFixture();
        using var http = new HttpClient(fixture);
        var agent = Loop(http, new RecordingReader());
        // This exceeds the old character guard, but is small in o200k_base. The response also exceeds
        // the old 256 Ki character guard while fitting comfortably within the new token budget.
        var answer = new string('x', 300_000);
        var large = new ResponseFixture(Answer(answer));
        using var largeHttp = new HttpClient(large);
        var defaultClient = Client(largeHttp);
        var accepted = await new AgentLoop(defaultClient, []).RunAsync(new string('x', 96 * 1024 + 1));
        Expect(accepted.Status == TurnStatus.Completed && accepted.Steps.Single().Text == answer &&
            large.Requests.Single().GetProperty("max_output_tokens").GetInt32() == 128_000,
            "An obsolete character limit prevented a valid long exchange.");

        var excess = await agent.RunAsync(string.Concat(Enumerable.Repeat(" a", 272_001)));
        Expect(excess.Status == TurnStatus.InvalidResponse && excess.Error!.Contains("272000 tokens", StringComparison.Ordinal)
            && fixture.Requests.Count == 0,
            "Oversized context reached the model endpoint.");
        var near = new ResponseFixture(Answer("Enough evidence."));
        using var nearHttp = new HttpClient(near);
        var constrained = Client(nearHttp, maxInputTokens: 4096);
        var close = await new AgentLoop(constrained, []).RunAsync(string.Concat(Enumerable.Repeat(" a", 3700)));
        Expect(close is { Status: TurnStatus.Completed, Diagnostics.Requests: [{ Input.EstimatedTokens: <= 4096 }] } &&
            Guidance(near.Requests.Single()).Contains("Limit tool output", StringComparison.Ordinal),
            "A nearly full request must include a warning within the configured limit.");

        var tight = new ResponseFixture(ToolStream("read", "read_file", ReadFirst), Answer("Enough."));
        using var tightHttp = new HttpClient(tight);
        var outputId = Guid.NewGuid();
        var data = new { content = string.Concat(Enumerable.Repeat(" line", 2000)) };
        var receipt = JsonSerializer.Serialize(new { callId = outputId, data });
        var longRead = WorkspaceTools.ReadFile((_, _, _, _) =>
            Task.FromResult(new ToolResult(ToolStatus.Completed, receipt) { OutputId = outputId }));
        var fitted = await new AgentLoop(Client(tightHttp, 4096), [longRead], 3)
            .RunAsync(string.Concat(Enumerable.Repeat(" a", 2500)));
        Expect(fitted.Status == TurnStatus.Completed && tight.Requests.Count == 2 &&
            fitted.Diagnostics!.Requests[1].Input is { EstimatedTokens: <= 4096, ToolOutputs: > 500 and < 1400 } &&
            LastOutput(tight.Requests[1].GetProperty("input")).Contains("contextTruncated", StringComparison.Ordinal),
            $"Tool did not fit remaining input: {fitted.Error}, {fitted.Diagnostics?.Requests.Last().Input?.ToolOutputs} tokens.");

        var call = Function("a", "read_file", ReadFirst);
        var privateItem = new
        {
            type = "reasoning",
            id = "rs_budget",
            summary = Array.Empty<object>(),
            encrypted_content = string.Concat(Enumerable.Repeat(" x", 5000))
        };
        var continued = new ResponseFixture(Start(1, "a") + Finish(1, call) + Completed(privateItem, call));
        using var continuedHttp = new HttpClient(continued);
        var client = Client(continuedHttp, maxInputTokens: 4096);
        var reader = new RecordingReader();
        var interrupted = await new AgentLoop(client, [reader]).RunAsync("Check first.");
        Expect(interrupted.Status == TurnStatus.InvalidResponse && interrupted.RequestNumber == 2 &&
            interrupted.Error!.Contains("4096 tokens", StringComparison.Ordinal) && reader.Started is ["first"] &&
            continued.Requests.Count == 1, "Continuation escaped the input budget or replayed a tool.");

        var small = Client(http, maxInputTokens: 5);
        var tooSmall = await new AgentLoop(small, [new RecordingReader()]).RunAsync("ok");
        Expect(tooSmall.Status == TurnStatus.InvalidResponse && fixture.Requests.Count == 0,
            "Input budget ignored instructions and schemas.");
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
