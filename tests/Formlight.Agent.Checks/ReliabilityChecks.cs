using System.Collections.Immutable;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ReliabilityChecks
{
    internal static async Task CorrectOutputId(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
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
        var result = await new AgentLoop(Client(http), WorkspaceTools.Create(session), 6, record: true).RunAsync("Read.", token);
        Expect(result.Status == TurnStatus.Completed && index == 4 && !File.Exists(Path.Combine(files.First, "forbidden")) &&
            result.Steps[1].Exchanges[0].Result.Status == ToolStatus.Skipped && result.TotalUsage() == (92L, 28L) &&
            result.Recording!.Requests[1].Replay(result.Steps[1]) == "Matched", $"Failed correction: {result.Error}");
    }

    internal static async Task RejectedBatchSummary(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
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
                var result = await loop.RunAsync(turn, token);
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
                await loop.RunAsync(later, token);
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

    internal static async Task RepeatedRejection(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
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
            var result = await new AgentLoop(Client(http), tools, limit).RunAsync("Stop.", token);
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
            Expect(result is { Status: TurnStatus.Completed, RequestNumber: 2, Evidence.AnswerOnly: AnswerReason.User } &&
                dispatches == (before ? 0 : 1) &&
                result.Steps[0].Exchanges[^1].Result.Status == ToolStatus.Skipped &&
                !last.TryGetProperty("tools", out _) && last.GetRawText().Contains("confirmed", StringComparison.Ordinal) == !before &&
                turn.Snapshot.FollowUps is [{ Text: "queued" }] && !turn.Steer(id, "late") && !turn.FinishEarly(id),
                "Finish ran an operation twice, dropped evidence or consumed a queued message.");
        }
    }

    internal static async Task LateSteering(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        using var turn = new ConversationStore(files.History).Begin(new("p", "main", null, null, "local"), "Review.");
        var id = turn.Snapshot.TurnId;
        var reader = new RecordingReader();
        var clock = new ManualClock();
        const string stale = """{"path":"first"}""";
        var model = new RecordingModel(
            [.. Call("a", stale), .. Call("b", stale), new ResponseCompleted()],
            Operation("read_file", """{"path":"last"}"""),
            [new RequestSending(), new ReasoningProgress(), .. Call("late", stale), new ResponseCompleted()],
            [new TextDelta("Done."), new ResponseCompleted()]);
        var loop = new AgentLoop(model, [reader], maxRequests: 5, clock: clock);
        loop.Activity += item =>
        {
            if (item is { Number: 1, Phase: RequestPhase.Arguments })
                Expect(turn.Steer(id, "Correct"), "Correction refused.");
            if (item.Phase == RequestPhase.Waiting)
                clock.Advance(5);
            if (item.Phase == RequestPhase.Reasoning)
            {
                clock.Advance(1);
                Expect(item.ElapsedMs == 1000 && item.SinceEventMs == 1000 && turn.FinishEarly(id),
                    "No live progress or finish lost during reasoning.");
            }
        };

        var result = await loop.RunAsync(turn, token);
        Expect(result is { Status: TurnStatus.Completed, Evidence.Skipped: 3 } && reader.Started is ["last"] &&
            model.Requests[1].Instructions is [{ RequestNumber: 2, Text: "Correct" }] &&
            model.Requests[^1].RemainingRequests == 0, "Stale work ran or the correction or final summary was lost.");
    }

    internal static async Task StreamDrain(CancellationToken token)
    {
        foreach (var complete in new[] { false, true })
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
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
            foreach (var mode in new[] { "answer", "compact", "tight" })
            {
                var compact = mode == "compact";
                var fixture = new ResponseFixture(compact ? ToolStream("last", "read_file", "{}") : Answer("Summary."), Answer("Summary."));
                using var http = new HttpClient(fixture);
                var client = Client(http, mode == "tight" ? 4096 : 32768);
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
                if (mode == "tight")
                {
                    var failed = new ToolExchange(new("first", "bash", "{}"), new(ToolStatus.Failed, "CHECK_FAILED"));
                    steps = steps.Insert(0, new AgentStep("", [failed]));
                }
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
                var body = fixture.Requests[^1].GetProperty("input");
                var sent = body.EnumerateArray().Select(i => i.GetProperty("content")[0].GetProperty("text").GetString()!)
                    .Where(t => t.StartsWith("Repository evidence:\nread_output", StringComparison.Ordinal)).ToArray();
                var visible = sent.Where(t => !t.Contains("contentOmitted", StringComparison.Ordinal))
                    .Select(t => JsonElement.Parse(t.Split("Completed ", 2)[1]).GetProperty("data").GetProperty("start").GetInt32())
                    .ToArray();
                Expect(input is not null && (input.Compaction is not null) == compact &&
                    input.Diffs.Select(d => d.Start).SequenceEqual(compact ? [] : visible), "Wrong historical diff coverage.");
                var text = body.GetRawText();
                Expect(text.Contains(id.ToString(), StringComparison.Ordinal), "Lost the page source.");
                if (mode == "tight")
                {
                    Expect(visible.Length > 0 && sent.Length < pages && input!.EstimatedTokens <= 4096 &&
                        text.Contains("pairs omitted", StringComparison.Ordinal) && text.Contains("CHECK_FAILED", StringComparison.Ordinal),
                        "Lost an earlier failure or omitted pages without notice.");
                }
                else
                {
                    Expect(sent.Length == pages && visible.Length == (compact && pages > 128 ? 0 : pages),
                        "Missing historical page metadata.");
                }
            }
        }
    }

    internal static async Task ParallelReadTools(CancellationToken token)
    {
        // 1. Concurrent read-only overlap, reverse completion order, exact CallId pairing and sibling failure isolation.
        var inFlight = 0;
        var maxConcurrent = 0;
        var allThreeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parallelReader = WorkspaceTools.ReadFile(async (path, _, _, ct) =>
        {
            var active = Interlocked.Increment(ref inFlight);
            while (true)
            {
                var seen = Volatile.Read(ref maxConcurrent);
                if (active <= seen || Interlocked.CompareExchange(ref maxConcurrent, active, seen) == seen)
                    break;
            }
            if (active == 3)
                allThreeEntered.TrySetResult();
            await allThreeEntered.Task.WaitAsync(ct);
            try
            {
                if (path == "r1")
                {
                    await releaseFirst.Task.WaitAsync(ct);
                    return new ToolResult(ToolStatus.Completed, "content-r1");
                }
                if (path == "r2")
                {
                    await releaseSecond.Task.WaitAsync(ct);
                    releaseFirst.TrySetResult();
                    return new ToolResult(ToolStatus.Failed, "missing-r2");
                }
                releaseSecond.TrySetResult();
                return new ToolResult(ToolStatus.Completed, "content-r3");
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }, parallelReadOnly: true);

        ModelEvent[] threeReads =
        [
            .. Call("a", """{"path":"r1"}"""),
            .. Call("b", """{"path":"r2"}"""),
            .. Call("c", """{"path":"r3"}"""),
            new ResponseCompleted()
        ];
        var orderModel = new RecordingModel(threeReads, [new TextDelta("Done."), new ResponseCompleted()]);
        var orderTurn = await new AgentLoop(orderModel, [parallelReader]).RunAsync("Read three.", token);
        Expect(maxConcurrent == 3 && orderTurn.Status == TurnStatus.Completed &&
            orderTurn.Diagnostics!.Requests[0].Dispatched == 3 &&
            orderTurn.Steps[0].Exchanges is
            [
            { Call.Id: "a", Result: { Status: ToolStatus.Completed, Content: "content-r1" } },
            { Call.Id: "b", Result: { Status: ToolStatus.Failed, Content: "missing-r2" } },
            { Call.Id: "c", Result: { Status: ToolStatus.Completed, Content: "content-r3" } }
            ], $"Parallel reads lost concurrency, order or failure isolation (max={maxConcurrent}).");

        // 2. Write barrier isolates before/after parallel waves ([read1, read2, write, read3, read4]).
        var wave1Count = 0;
        var wave1Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wave2Count = 0;
        var wave2Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedBeforeWrite = 0;
        var writeFinished = 0;
        var writeSawBefore = -1;
        var afterSawWrite = true;
        var barrierReader = WorkspaceTools.ReadFile(async (path, _, _, ct) =>
        {
            if (path is "w1a" or "w1b")
            {
                if (Interlocked.Increment(ref wave1Count) == 2)
                    wave1Ready.TrySetResult();
                await wave1Ready.Task.WaitAsync(ct);
                Interlocked.Increment(ref completedBeforeWrite);
                return new ToolResult(ToolStatus.Completed, path);
            }
            if (Volatile.Read(ref writeFinished) != 1)
                afterSawWrite = false;
            if (Interlocked.Increment(ref wave2Count) == 2)
                wave2Ready.TrySetResult();
            await wave2Ready.Task.WaitAsync(ct);
            return new ToolResult(ToolStatus.Completed, path);
        }, parallelReadOnly: true);
        var barrierWriter = new BarrierWriteTool(() =>
        {
            writeSawBefore = Volatile.Read(ref completedBeforeWrite);
            Interlocked.Exchange(ref writeFinished, 1);
            return new ToolResult(ToolStatus.Completed, "written");
        });
        ModelEvent[] mixed =
        [
            .. Call("1", """{"path":"w1a"}"""),
            .. Call("2", """{"path":"w1b"}"""),
            .. Call("3", "{}", "write_barrier"),
            .. Call("4", """{"path":"w2a"}"""),
            .. Call("5", """{"path":"w2b"}"""),
            new ResponseCompleted()
        ];
        var barrierModel = new RecordingModel(mixed, [new TextDelta("Ordered."), new ResponseCompleted()]);
        var barrierTurn = await new AgentLoop(barrierModel, [barrierReader, barrierWriter]).RunAsync("Mixed.", token);
        Expect(barrierTurn.Status == TurnStatus.Completed && writeSawBefore == 2 && afterSawWrite &&
            barrierTurn.Steps[0].Exchanges.Select(e => e.Call.Id).SequenceEqual(["1", "2", "3", "4", "5"]) &&
            barrierTurn.Steps[0].Exchanges.All(e => e.Result.Status == ToolStatus.Completed),
            $"Write barrier violated (before={writeSawBefore}, afterSawWrite={afterSawWrite}).");

        // 3. Wave concurrency cap (4) skips wave 2 when steered during wave 1, and cancels cleanly when stopped.
        using (var steerFiles = new WorkspaceFixture())
        {
            var store = new ConversationStore(steerFiles.History);
            var target = new WorkspaceBinding("sample", "main", "test", null, "local", "folder", "repo");
            using var turn = store.Begin(target, "Five reads");
            var waveEntered = 0;
            var waveFull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var steerReader = WorkspaceTools.ReadFile(async (path, _, _, ct) =>
            {
                if (Interlocked.Increment(ref waveEntered) == 4)
                {
                    Expect(turn.Steer(turn.Snapshot.TurnId, "Stop before wave 2."), "Steering failed during wave 1.");
                    waveFull.TrySetResult();
                }
                await waveFull.Task.WaitAsync(ct);
                return new ToolResult(ToolStatus.Completed, path);
            }, parallelReadOnly: true);
            ModelEvent[] five =
            [
                .. Call("p1", """{"path":"p1"}"""), .. Call("p2", """{"path":"p2"}"""),
                .. Call("p3", """{"path":"p3"}"""), .. Call("p4", """{"path":"p4"}"""),
                .. Call("p5", """{"path":"p5"}"""), new ResponseCompleted()
            ];
            var steerModel = new RecordingModel(five, [new TextDelta("Steered."), new ResponseCompleted()]);
            var steerResult = await new AgentLoop(steerModel, [steerReader]).RunAsync(turn, token);
            Expect(steerResult.Status == TurnStatus.Completed && steerResult.Evidence?.Skipped == 1 &&
                steerResult.Steps[0].Exchanges.Take(4).All(e => e.Result.Status == ToolStatus.Completed) &&
                steerResult.Steps[0].Exchanges[4].Result.Status == ToolStatus.Skipped,
                "Steering during wave 1 did not skip wave 2.");
        }

        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var entered = 0;
            var allFour = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelReader = WorkspaceTools.ReadFile(async (_, _, _, ct) =>
            {
                if (Interlocked.Increment(ref entered) == 4)
                    allFour.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ToolResult(ToolStatus.Completed, "never");
            }, parallelReadOnly: true);
            ModelEvent[] five =
            [
                .. Call("c1", """{"path":"c1"}"""), .. Call("c2", """{"path":"c2"}"""),
                .. Call("c3", """{"path":"c3"}"""), .. Call("c4", """{"path":"c4"}"""),
                .. Call("c5", """{"path":"c5"}"""), new ResponseCompleted()
            ];
            var cancelModel = new RecordingModel(five);
            var pending = new AgentLoop(cancelModel, [cancelReader]).RunAsync("Cancel wave.", stop.Token);
            var reached = await Task.WhenAny(allFour.Task, pending, Task.Delay(TimeSpan.FromSeconds(5), token));
            Expect(reached == allFour.Task, "Parallel wave did not reach 4 concurrent reads.");
            await stop.CancelAsync();
            var cancelled = await pending;
            Expect(cancelled.Status == TurnStatus.Cancelled &&
                cancelled.Steps[0].Exchanges.Take(4).All(e => e.Result.Status == ToolStatus.Cancelled) &&
                cancelled.Steps[0].Exchanges[4].Result.Status == ToolStatus.Skipped,
                "Parallel wave cancellation did not report Cancelled for in-flight reads and Skipped for queued wave.");
        }

        // 4. Real WorkspaceTools.Create metadata and concurrent LocalWorkspaceSession read execution.
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        File.WriteAllText(Path.Combine(files.First, "one.txt"), "ONE\n");
        File.WriteAllText(Path.Combine(files.First, "two.txt"), "TWO\n");
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var tools = WorkspaceTools.Create(session, includePatch: true, skills: (_, _, _) => Task.FromResult<SkillDocument?>(null));
        var byName = tools.ToDictionary(t => t.Definition.Name);
        foreach (var parallel in new[] { "read_file", "find_files", "search_text", "read_output", "read_skill" })
            Expect(byName[parallel].Definition is { MayWrite: false, ParallelReadOnly: true }, $"{parallel} must be ParallelReadOnly.");
        foreach (var serial in new[] { "bash", "apply_patch", "commit_patch" })
            Expect(!byName[serial].Definition.ParallelReadOnly, $"{serial} must stay serial.");

        ModelEvent[] realBatch =
        [
            .. Call("rf1", """{"path":"one.txt"}"""),
            .. Call("rf2", """{"path":"two.txt"}"""),
            .. Call("ff", """{"name":"two"}""", "find_files"),
            .. Call("st", """{"query":"ONE"}""", "search_text"),
            new ResponseCompleted()
        ];
        var realModel = new RecordingModel(realBatch, [new TextDelta("All read."), new ResponseCompleted()]);
        var realTurn = await new AgentLoop(realModel, tools).RunAsync("Read real workspace.", token);
        Expect(realTurn.Status == TurnStatus.Completed &&
            realTurn.Steps[0].Exchanges.Select(e => e.Call.Id).SequenceEqual(["rf1", "rf2", "ff", "st"]) &&
            realTurn.Steps[0].Exchanges.All(e => e.Result.Status == ToolStatus.Completed) &&
            realTurn.Steps[0].Exchanges[0].Result.Content.Contains("ONE", StringComparison.Ordinal) &&
            realTurn.Steps[0].Exchanges[1].Result.Content.Contains("TWO", StringComparison.Ordinal) &&
            realTurn.Steps[0].Exchanges[2].Result.Content.Contains("two.txt", StringComparison.Ordinal) &&
            realTurn.Steps[0].Exchanges[3].Result.Content.Contains("one.txt", StringComparison.Ordinal),
            "Concurrent LocalWorkspaceSession reads failed or scrambled results.");
    }

    private sealed class BarrierWriteTool(Func<ToolResult> run) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("write_barrier", "Test serial write barrier.",
            JsonElement.Parse("""{"type":"object","properties":{},"additionalProperties":false}"""), MayWrite: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            return (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(run());
            };
        }
    }
}
