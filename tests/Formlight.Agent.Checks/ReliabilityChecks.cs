using System.Collections.Immutable;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ReliabilityChecks
{
    private static ResponsesModelClient Client(HttpClient http)
    {
        return new(http, new("https://provider.invalid/api"), "dummy-fixture", "fixture");
    }

    internal static async Task CorrectOutputId()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        var write = Function("prefix", "bash", """{"command":"echo sentinel > forbidden"}""");
        var bad = Function("bad", "read_output", """{"output_id":"not-a-real-id","field":"content"}""");
        var index = 0;
        var saved = Guid.Empty;
        var fixture = new ResponseFixture
        {
            Respond = request =>
            {
                var input = request.GetProperty("input");
                switch (++index)
                {
                    case 1: return ToolStream("source", "read_file", """{"path":"guide.txt"}""");
                    case 2:
                        saved = JsonElement.Parse(LastOutput(input)).GetProperty("callId").GetGuid();
                        return Start(0, "prefix", "bash") + Finish(0, write) + Start(1, "bad", "read_output") +
                            Finish(1, bad) + Completed(write, bad);
                    case 3:
                        var outputs = input.EnumerateArray().Where(i => i.TryGetProperty("output", out _)).TakeLast(2).ToArray();
                        Expect(outputs[0].GetProperty("call_id").GetString() == "prefix" &&
                            outputs[1].GetProperty("call_id").GetString() == "bad" &&
                            LastOutput(input).Contains("output_id", StringComparison.Ordinal) &&
                            !input.GetRawText().Contains("not-a-real-id", StringComparison.Ordinal), "Unsafe correction or unpaired batch.");
                        return ToolStream("retry", "read_output", JsonSerializer.Serialize(new { output_id = saved, field = "content" }));
                    default:
                        Expect(JsonElement.Parse(LastOutput(input)).GetProperty("data").GetProperty("outputId").GetGuid() == saved,
                            "Correction lost the original receipt.");
                        return Answer("Recovered.");
                }
            }
        };
        using var http = new HttpClient(fixture);
        var result = await new AgentLoop(Client(http), WorkspaceTools.Create(session), 6, record: true).RunAsync("Read.");
        Expect(result.Status == TurnStatus.Completed && index == 4 && !File.Exists(Path.Combine(files.First, "forbidden")) &&
            result.Steps[1].Exchanges[0].Result.Status == ToolStatus.Skipped && result.TotalUsage() == (92L, 28L) &&
            result.Recording!.Requests[1].Replay(result.Steps[1]) == "Matched", $"Failed correction: {result.Error}");
    }

    internal static async Task RejectedBatchSummary()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        var store = new ConversationStore(files.History);
        var write = Function("prefix", "bash", """{"command":"echo UNSENT_BASH > forbidden"}""");
        var patch = Function("preview", "apply_patch", """{"patch":"*** Begin Patch\n*** Add File: never\n+UNSENT_PATCH\n*** End Patch"}""");
        var bad = Function("bad", "read_output", """{"output_id":"invalid-id","field":"content"}""");
        var batch = Start(0, "prefix", "bash") + Finish(0, write) + Start(1, "preview", "apply_patch") + Finish(1, patch) +
            Start(2, "bad", "read_output") + Finish(2, bad) + Completed(write, patch, bad);
        foreach (var compact in new[] { false, true })
        {
            Guid id;
            var read = ToolStream("read", "read_file", """{"path":"guide.txt"}""");
            var fixture = new ResponseFixture(batch, read, Answer(compact ? "Checkpoint" : "Done"), Answer("Next"));
            using var http = new HttpClient(fixture);
            var loop = new AgentLoop(Client(http), WorkspaceTools.Create(session, true), compact ? 5 : 3);
            using (var turn = store.Begin(session.Target, "Inspect", editing: true))
            {
                id = turn.Snapshot.ConversationId;
                if (compact)
                {
                    loop.Progress += (number, _) =>
                    {
                        if (number == 2 && turn.Snapshot.Instructions.IsEmpty)
                            Expect(turn.Steer(turn.Snapshot.TurnId, "/compact"), "Could not request compaction.");
                    };
                }
                var result = await loop.RunAsync(turn);
                Expect(result.Status == TurnStatus.Completed && result.Diagnostics!.Requests[0].Dispatched == 0,
                    "Rejected batch interrupted the turn or executed.");
            }
            var saved = store.Latest().Single(t => t.ConversationId == id);
            var receipts = saved.Result.Steps[0].Exchanges;
            Expect(receipts is
                [{ Call.OperationId: null, Result.Status: ToolStatus.Skipped },
                { Result.Status: ToolStatus.Skipped }, { Result.Status: ToolStatus.InvalidArguments }] &&
                receipts[0].Call.Arguments.Contains("UNSENT_BASH", StringComparison.Ordinal) &&
                receipts[1].Call.Arguments.Contains("UNSENT_PATCH", StringComparison.Ordinal) &&
                !File.Exists(Path.Combine(files.First, "forbidden")), "Local receipt lost or rejected command executed.");
            if (!compact)
            {
                using var later = store.Begin(session.Target, "Next turn", resume: id);
                await loop.RunAsync(later);
            }
            Expect(fixture.Requests.Count == 4 && fixture.Requests[2].GetProperty("instructions").GetString()!
                .Contains("conversation checkpoint", StringComparison.Ordinal) == compact, "Missing summary, history or compaction request.");
            var summary = fixture.Requests[2].GetProperty("input").GetRawText();
            Expect(summary.Contains("output_id", StringComparison.Ordinal) && summary.Contains("Skipped", StringComparison.Ordinal) &&
                summary.Contains("InvalidArguments", StringComparison.Ordinal), "Summary omitted the rejection or correction field.");
            foreach (var body in fixture.Requests.Skip(1))
            {
                var input = body.GetProperty("input").GetRawText();
                Expect(!input.Contains("UNSENT_", StringComparison.Ordinal) && !input.Contains("invalid-id", StringComparison.Ordinal),
                    "Rejected arguments resurfaced in model input.");
            }
        }
    }

    internal static async Task RejectedUsage()
    {
        var reported = new TokenUsage(123, 45) { Cost = new("USD", 0.25m, true) };
        var model = new RecordingModel([.. Call("bad", "{}", "unknown"), new ResponseCompleted(reported)]);
        var result = await new AgentLoop(model, []).RunAsync("Reject.");
        Expect(result.Status == TurnStatus.InvalidResponse && result.Steps.IsEmpty &&
            result.TotalUsage() == (123L, 45L) && CostSummary.Include(result) is { Missing: 0, Totals: [{ Amount: 0.25m }] },
            "A rejected batch lost reported usage or cost.");

        var bad = Completed(Function("unverified", "read_file", "{}"));
        using var http = new HttpClient(new ResponseFixture(bad));
        var invalid = await new AgentLoop(Client(http), [new RecordingReader()]).RunAsync("Reject.");
        Expect(invalid.Status == TurnStatus.InvalidResponse && invalid.Steps.IsEmpty && invalid.TotalUsage() == (23L, 7L),
            "Protocol rejection discarded an explicit usage report.");
        var duplicate = new RecordingModel([new ResponseCompleted(reported), new ResponseCompleted(new(78, 3))]);
        var repeated = await new AgentLoop(duplicate, []).RunAsync("Reject.");
        Expect(repeated.Status == TurnStatus.InvalidResponse && repeated.TotalUsage() == (123L, 45L),
            "A contradictory completion replaced the original charge.");
    }

    internal static async Task RepeatedRejection()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        var tools = WorkspaceTools.Create(session, true);
        foreach (var limit in new[] { 6, 24, 32 })
        {
            var index = 0;
            var fixture = new ResponseFixture
            {
                Respond = request =>
                {
                    index++;
                    if (index <= 3)
                        return ToolStream($"bad{index}", "read_output", $$"""{"output_id":"invalid-{{index}}","field":"stdout"}""");
                    Expect(!request.TryGetProperty("tools", out _) && !request.GetRawText().Contains("invalid-", StringComparison.Ordinal),
                        "Repeated invalid ID escaped into the summary or left tools enabled.");
                    return Answer("No evidence.");
                }
            };
            using var http = new HttpClient(fixture);
            var result = await new AgentLoop(Client(http), tools, limit).RunAsync("Stop.");
            Expect(result is { Status: TurnStatus.Completed, RequestNumber: 4, Evidence.Stalled: true } &&
                result.TotalUsage() == (92L, 28L) && result.Diagnostics!.Requests.Take(3).All(r =>
                    r is { BatchAccepted: false, Dispatched: 0, TransportStarted: true, ResponseReceived: true }),
                "Unbounded correction or lost metrics.");
        }
    }

    internal static async Task FinishAtBoundary()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        foreach (var before in new[] { true, false })
        {
            using var turn = store.Begin(new("p", "main", null, null, "local"), "Review.");
            var id = turn.Snapshot.TurnId;
            var dispatches = 0;
            var tool = WorkspaceTools.ReadFile((_, _, _, _) =>
            {
                dispatches++;
                Expect(!before && turn.FinishEarly(id), "Tool started after early finish or finish lost.");
                return Task.FromResult(new ToolResult(ToolStatus.Completed, "confirmed"));
            });
            var first = Function("first", "read_file", """{"path":"first"}""");
            var second = Function("second", "read_file", """{"path":"last"}""");
            var fixture = new ResponseFixture(Start(0, "first") + Finish(0, first) + Start(1, "second") + Finish(1, second) +
                Completed(first, second), Answer("Done."))
            {
                BeforeResponse = (index, _) =>
                {
                    if (index == 0 && before)
                        Expect(turn.FinishEarly(id), "Could not finish while waiting.");
                    return Task.CompletedTask;
                }
            };
            using var http = new HttpClient(fixture);
            Expect(!turn.FinishEarly(Guid.NewGuid()) && turn.Queue(id, "queued"), "Incorrect turn ownership.");
            var result = await new AgentLoop(Client(http), [tool], 24).RunAsync(turn);
            var last = fixture.Requests.Last();
            Expect(result is { Status: TurnStatus.Completed, RequestNumber: 2 } && dispatches == (before ? 0 : 1) &&
                result.Steps[0].Exchanges[^1].Result.Status == ToolStatus.Skipped &&
                !last.TryGetProperty("tools", out _) && last.GetRawText().Contains("confirmed", StringComparison.Ordinal) == !before &&
                turn.Snapshot.FollowUps is [{ Text: "queued" }] && !turn.Steer(id, "late") && !turn.FinishEarly(id),
                "Finish ran an operation twice, dropped evidence or consumed a queued message.");
        }
    }

    internal static async Task LateSteering()
    {
        using var files = new WorkspaceFixture();
        using var turn = new ConversationStore(files.History).Begin(new("p", "main", null, null, "local"), "Review.");
        var id = turn.Snapshot.TurnId;
        var reader = new RecordingReader();
        var clock = new DeadlineChecks.ManualClock();
        var model = new RecordingModel
        {
            Respond = request =>
            {
                if (request.Number == 19)
                    Expect(request.Instructions is [{ RequestNumber: 19, Text: "Correct" }], "Steering missed the next request.");
                if (request.Number == 22)
                    return [new RequestSending(), new ReasoningProgress(), .. Call("late", """{"path":"first"}"""), new ResponseCompleted()];
                if (request.Number == 23)
                {
                    Expect(request.RemainingRequests == 0, "Finish failed to reserve the next request.");
                    return [new TextDelta("Done."), new ResponseCompleted()];
                }
                if (request.Number == 18)
                {
                    Expect(turn.Steer(id, "Correct"), "Steering refused.");
                    return [.. Enumerable.Range(0, 11).SelectMany(i => Call(i.ToString(), """{"path":"first"}""")), new ResponseCompleted()];
                }
                return Operation("read_file", $$"""{"path":"file-{{request.Number}}"}""");
            }
        };
        var loop = new AgentLoop(model, [reader], 24, clock: clock);
        loop.Activity += item =>
        {
            if (item is { Number: 22, Phase: RequestPhase.Waiting })
                clock.Advance(157);
            if (item is { Number: 22, Phase: RequestPhase.Reasoning })
            {
                clock.Advance(10);
                Expect(item.ElapsedMs == 10000 && item.SinceEventMs == 10000 && turn.FinishEarly(id),
                    "No live progress or finish lost during reasoning.");
            }
        };
        var result = await loop.RunAsync(turn);
        Expect(result is { Status: TurnStatus.Completed, RequestNumber: 23, Evidence.Skipped: 12 } &&
            reader.Started.Count == 20 && result.Steps[17].Exchanges.All(e => e.Result.Status == ToolStatus.Skipped),
            "Steering or finish failed to block the remaining calls.");
    }

    internal static async Task StreamDrain()
    {
        foreach (var complete in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            var stream = new HeldStream(complete ? Answer("Visible.") : "");
            var fixture = new ResponseFixture
            {
                StreamingContent = () => new StreamContent(stream) { Headers = { ContentType = new("text/event-stream") } }
            };
            using var http = new HttpClient(fixture);
            var loop = new AgentLoop(Client(http), []);
            RequestActivity? last = null;
            loop.Activity += item => last = item;
            var run = loop.RunAsync("Wait.", stop.Token);
            var reached = await Task.WhenAny(run, stream.Waiting.Task, Task.Delay(TimeSpan.FromSeconds(5), stop.Token));
            var waiting = last?.Phase;
            await stop.CancelAsync();
            var result = await run;
            Expect(reached == stream.Waiting.Task, $"Stream did not reach the held read ({complete}, {waiting}, {result.Status}).");
            Expect(waiting == (complete ? RequestPhase.Draining : RequestPhase.Waiting) &&
                result is { Status: TurnStatus.Cancelled, StopReason: StopReason.User } &&
                result.Diagnostics!.Requests.Single().Interrupted?.Phase == waiting &&
                (complete ? result.TotalUsage() == (23L, 7L) : result.TotalUsage() is null) && result.Steps.IsEmpty,
                $"Wrong phase or usage when cancelling {waiting}: {result.Status}.");
        }
    }

    // Keep the actual SDK reader inside an HTTP body with no EOF until the caller cancels it.
    private sealed class HeldStream(string prefix) : MemoryStream(System.Text.Encoding.UTF8.GetBytes(prefix))
    {
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position < Length)
                return base.Read(buffer.Span);
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    internal static async Task HistoryPages()
    {
        var id = Guid.NewGuid();
        foreach (var pages in new[] { 128, 129, 160 })
        {
            var history = Enumerable.Range(0, pages).Chunk(16).Select(group => new AgentStep("",
                [.. group.Select(i => new ToolExchange(new($"call{i}", "read_output", "{}"),
                    new(ToolStatus.Completed, JsonSerializer.Serialize(new
                    {
                        data = new { outputId = id, field = "diff", start = i, end = i + 1, total = pages, content = "a" }
                    }))))])).ToImmutableArray();
            foreach (var compact in new[] { false, true })
            {
                var fixture = new ResponseFixture(compact ? ToolStream("last", "read_file", "{}") : Answer("Summary."), Answer("Summary."));
                using var http = new HttpClient(fixture);
                var client = Client(http);
                ModelContinuation? previous = null;
                if (compact)
                {
                    await foreach (var item in client.StreamAsync(new(1, "Read.", [], [], 2), default))
                    {
                        if (item is ResponseCompleted completed)
                            previous = completed.Continuation;
                    }
                }
                var latest = new ToolExchange(new("last", "read_file", "{}"), new(ToolStatus.Completed, "ok"));
                var steps = compact ? history.Add(new AgentStep("", [latest])) : history;
                var request = new ModelRequest(steps.Length + 1, "Read.", [], steps, compact ? 2 : 0, previous)
                {
                    Policy = new(ToolBatchTokens: 128),
                    Instructions = compact ? [new(steps.Length + 1, "/compact")] : []
                };

                RequestPrepared? input = null;
                await foreach (var item in client.StreamAsync(request, default))
                {
                    if (item is RequestPrepared prepared)
                        input = prepared;
                }
                Expect(input is not null && (input.Compaction is not null) == compact &&
                    input.Diffs.Length == (compact || pages > 128 ? 0 : pages), "Wrong historical diff coverage.");
                var body = fixture.Requests[^1].GetRawText();
                Expect(body.Contains(id.ToString(), StringComparison.Ordinal) &&
                    body.Contains("contentOmitted", StringComparison.Ordinal) == (pages > 128), "Missing historical page metadata.");
            }
        }
    }
}
