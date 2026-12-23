using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Components.Transcript;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ConversationChecks
{
    private static readonly WorkspaceBinding Target = new("sample", "main", "test", null, "local", "folder", "repo");

    internal static async Task Steering()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(Target, "Original question");
        var id = turn.Snapshot.TurnId;

        var first = Function("a", "read_file", """{"path":"first"}""");
        var second = Function("b", "read_file", """{"path":"second"}""");
        var stream = Start(0, "a") + Finish(0, first) + Start(1, "b") + Finish(1, second) + Completed(first, second);
        var fixture = new ResponseFixture(stream, Answer("Adjusted."));
        using var http = new HttpClient(fixture);
        var model = new ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "example", 512);
        var read = WorkspaceTools.ReadFile((path, _, _, _) =>
        {
            Expect(path == "first" && !turn.Steer(Guid.NewGuid(), "stale") && turn.Steer(id, "Stop after first."),
                "Steering not scoped to running turn or second tool unexpectedly ran.");
            return Task.FromResult(new ToolResult(ToolStatus.Completed, "first result"));
        });
        var result = await new AgentLoop(model, [read]).RunAsync(turn);
        Expect(result.Status == TurnStatus.Completed && result.Evidence?.Skipped == 1 && result.Steps[0].Exchanges is
            [{ Result.Status: ToolStatus.Completed }, { Result.Status: ToolStatus.Skipped }],
            "Lost the active call or dispatched past the correction.");
        var input = fixture.Requests[1].GetProperty("input");
        Expect(result.Recording is null && result.Diagnostics!.Requests[1].Input!.Parts.Any(p => p.Source == InputSource.Correction) &&
            input.GetArrayLength() == 7 && input[4].GetProperty("call_id").GetString() == "b" &&
            input[5].GetProperty("role").GetString() == "user" &&
            input[5].GetRawText().Contains("Stop after first.", StringComparison.Ordinal),
            "The correction must follow both paired results.");
        Expect(!turn.Steer(id, "late") && !turn.Cancel(id) &&
            store.Latest().Single().Instructions is [{ RequestNumber: 2, Text: "Stop after first." }],
            "Accepted late input or lost the correction.");
    }

    internal static async Task ReadDuringCheckpoint(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        using var current = store.Begin(Target, new string('x', 120_000));
        var id = current.Snapshot.ConversationId;
        var path = Directory.EnumerateFiles(files.History, "*.json", SearchOption.AllDirectories).Single();
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var view = store.Recent(id).GetEnumerator();
        Expect(view.MoveNext() && view.Current.Result.RequestNumber == 0, "Missing initial snapshot.");
        var model = new RecordingModel([new TextDelta("Done."), new ResponseCompleted()]);
        var result = await new AgentLoop(model, []).RunAsync(current, token);
        using var original = JsonDocument.Parse(reader);
        Expect(original.RootElement.GetProperty("result").GetProperty("requestNumber").GetInt32() == 0 &&
            view.Current.Result.RequestNumber == 0 && result.Status == TurnStatus.Completed &&
            store.Recent(id).First().Result.Status == TurnStatus.Completed, "Open reader blocked or changed a checkpoint.");

        using var live = store.Begin(Target, "Updating");
        var key = live.Snapshot;
        var queued = new ResponseGate();
        var updates = Task.Run(async () =>
        {
            for (var i = 0; i < 16; ++i)
            {
                Expect(live.Queue(key.TurnId, "note"), "Could not save a message.");
                await queued.BeforeResponse(i, token);
                Expect(live.Withdraw(key.TurnId, live.Snapshot.FollowUps.Single().Id) == "note", "Could not withdraw.");
            }
        }, token);
        try
        {
            await queued.WaitAsync(token);
            var snapshot = store.Recent(key.ConversationId).First();
            Expect(snapshot.FollowUps is [{ Text: "note" }], "The queued checkpoint was invisible.");
            queued.Release();
            do
            {
                var latest = store.Recent(key.ConversationId).First();
                var direct = store.At(key.ConversationId, key.Sequence);
                Expect(latest.TurnId == key.TurnId && latest.FollowUps.Length <= 1 &&
                    direct.TurnId == key.TurnId && direct.FollowUps.Length <= 1, "Unexpected concurrent snapshot.");
                await Task.Yield();
            } while (!updates.IsCompleted);
        }
        finally
        {
            queued.Release();
            await updates;
        }
        Expect(store.At(key.ConversationId, key.Sequence).FollowUps.IsEmpty, "Withdrawal was not persisted.");
    }

    internal static async Task FinalRequestSteering()
    {
        using var files = new WorkspaceFixture();
        using var turn = new ConversationStore(files.History).Begin(Target, "Question");
        var id = turn.Snapshot.TurnId;
        var model = new RecordingModel
        {
            Respond = request =>
            {
                Expect(request.RemainingRequests == 0 && !turn.CanSteer && !turn.Steer(id, "too late") &&
                    turn.Queue(id, "later"), "The final request accepted steering or rejected the next prompt.");
                return [new TextDelta("Done."), new ResponseCompleted()];
            }
        };
        await new AgentLoop(model, [], 1).RunAsync(turn);
        Expect(turn.Snapshot.FollowUps is [{ Text: "later" }] && !turn.Queue(id, "late") &&
            turn.Withdraw(id, turn.Snapshot.FollowUps.Single().Id) is null, "Follow-ups changed after completion.");
    }

    internal static async Task PendingMessages()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        Guid conversation;
        using (var turn = store.Begin(Target, "Message budgets"))
        {
            var id = turn.Snapshot.TurnId;
            conversation = turn.Snapshot.ConversationId;
            Expect(turn.Queue(id, new string('a', 8188)) && !turn.Queue(id, "🌅x") &&
                turn.Queue(id, "🌅") && !turn.Queue(id, "x"), "Separator or UTF-16 accounting is wrong.");
            var first = turn.Snapshot.FollowUps[0];
            Expect(turn.Withdraw(id, first.Id) == first.Text && turn.Snapshot.Remaining(true) == 8188,
                "Withdrawal did not free the message budget.");
            Expect(turn.Steer(id, "reserved-note") && turn.Cancel(id), "Could not cancel before model dispatch.");
            var model = new RecordingModel();
            await new AgentLoop(model, []).RunAsync(turn);
            Expect(model.Requests.Count == 0 && !turn.CanSteer, "A cancelled request started.");
        }
        using var next = store.Begin(Target, "Follow up", resume: conversation);
        var follow = new RecordingModel([new TextDelta("OK"), new ResponseCompleted()]);
        await new AgentLoop(follow, []).RunAsync(next);
        var context = follow.Requests.Single().Context.Facts;
        Expect(context.Contains("delivery unconfirmed", StringComparison.Ordinal) &&
            context.Contains("reserved-note", StringComparison.Ordinal) && !context.Contains("🌅", StringComparison.Ordinal),
            "A reserved correction was treated as delivered or an unsent follow-up was included.");
    }

    internal static async Task CancelledDraft()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        Guid id;
        using (var turn = store.Begin(Target, "Question"))
        {
            id = turn.Snapshot.ConversationId;
            var current = turn.Snapshot.TurnId;
            var read = WorkspaceTools.ReadFile((_, _, _, _) =>
            {
                Expect(turn.Steer(current, "discard") && turn.Withdraw(current, turn.Snapshot.Instructions.Single().Id) == "discard" &&
                    turn.Steer(current, "keep-correction"), "Steering withdrawal failed.");
                return Task.FromResult(new ToolResult(ToolStatus.Completed, "evidence") { HistorySummary = new string('z', 720) });
            });
            var model = new RecordingModel([.. Call("first", """{"path":"file"}"""), new ResponseCompleted()],
                [new TextDelta("partial reply"), new CallStarted("never", "read_file")]);
            var loop = new AgentLoop(model, [read]);
            loop.Progress += (_, text) =>
            {
                if (text is null)
                    return;
                Expect(turn.Withdraw(current, turn.Snapshot.Instructions.Single().Id) is null &&
                    turn.Steer(current, "never-delivered") && turn.Cancel(current), "Incorrect correction boundary.");
            };
            var result = await loop.RunAsync(turn);
            Expect(result is { Status: TurnStatus.Cancelled, StopReason: StopReason.User, Partial.Text: "partial reply", Steps.Length: 1 },
                $"Expected user cancellation with the draft and one completed step, got {result.Status} ({result.StopReason}).");
        }
        using var next = store.Begin(Target, "Continue", resume: id, policy: new(FactChars: 512));
        var follow = new RecordingModel([new TextDelta("Done"), new ResponseCompleted()]);
        await new AgentLoop(follow, []).RunAsync(next);
        var context = follow.Requests.Single().Context;
        var prior = context.Turns[0].Message + context.Facts;
        Expect(prior.Contains("keep-correction", StringComparison.Ordinal) && prior.Contains("partial reply", StringComparison.Ordinal)
            && !prior.Contains("discard", StringComparison.Ordinal) && !prior.Contains("never-delivered", StringComparison.Ordinal),
            "Interrupted steering lost context or repeated an unsent instruction.");
    }

    internal static async Task ResumeEvidence(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var path = Path.Combine(files.First, "source.cs");
        File.WriteAllText(path, new string('x', 1400) + " EARLY-LINE\n");
        Guid id;
        Guid output;
        using (var prior = new ConversationStore(files.History).Begin(session.Target, "Inspect the failing test."))
        {
            id = prior.Snapshot.ConversationId;
            var reads = Enumerable.Range(1, 7).SelectMany(i => Call($"r{i}", """{"path":"guide.txt"}"""));
            var seed = new RecordingModel(
                [.. Call("first", """{"path":"source.cs","start_line":1}"""), .. reads, new ResponseCompleted()],
                [new TextDelta("Unfinished report")]);
            var loop = new AgentLoop(seed, WorkspaceTools.Create(session));
            loop.Progress += (_, text) =>
            {
                if (text is not null)
                    prior.Cancel(prior.Snapshot.TurnId);
            };
            Expect(prior.Steer(prior.Snapshot.TurnId, "ONLY-REVIEW"), "Missing review constraint.");
            var result = await loop.RunAsync(prior, token);
            Expect(result.Status == TurnStatus.Cancelled && result.Steps[0].Exchanges.Length == 8, "Missing cancelled batch.");
            output = result.Steps[0].Exchanges[0].Result.OutputId!.Value;
        }

        File.WriteAllText(path, "NEW-CONTENT");
        var service = new ResponseFixture(ToolStream("verify", "read_file", """{"path":"source.cs"}"""), Answer("Done."));
        using var http = new HttpClient(service);
        using var next = new ConversationStore(files.History).Begin(session.Target, "Continue", resume: id);
        var resumed = await new AgentLoop(Client(http), WorkspaceTools.Create(session)).RunAsync(next, token);
        var body = service.Requests[0].GetProperty("input").GetRawText();
        var part = resumed.Diagnostics!.Requests[0].Input!.Parts.Single(p => p.Source == InputSource.History);
        Console.WriteLine($"Resumed history: {part.Tokens} tokens, early line: {body.Contains("EARLY-LINE", StringComparison.Ordinal)}.");
        Expect(body.Contains("EARLY-LINE", StringComparison.Ordinal) && body.Contains("source.cs", StringComparison.Ordinal)
            && body.Contains("ONLY-REVIEW", StringComparison.Ordinal) && body.Contains("Incomplete draft", StringComparison.Ordinal)
            && body.Contains("Unfinished report", StringComparison.Ordinal) && body.Contains("recheck", StringComparison.Ordinal)
            && !body.Contains("NEW-CONTENT", StringComparison.Ordinal) && !body.Contains(output.ToString(), StringComparison.Ordinal)
            && LastOutput(service.Requests[1].GetProperty("input")).Contains("NEW-CONTENT", StringComparison.Ordinal)
            && resumed.Steps[0].Exchanges.Length == 1,
            "Lost the earlier read, treated an old snapshot as current or leaked a handle.");
    }

    internal static async Task UnconfirmedCancellation()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(Target, "Write once" + string.Concat(Enumerable.Repeat(" prior", 3000)), editing: true);
        var id = turn.Snapshot.TurnId;
        Expect(turn.Steer(id, "VERIFY-ONLY"), "Lost correction.");
        var fake = new RecordingModel([.. Call("write", "{}", "write"), new ResponseCompleted()]);
        var result = await new AgentLoop(fake, [new CancelDuringWrite(turn)]).RunAsync(turn);
        Expect(result is { Status: TurnStatus.Interrupted, StopReason: StopReason.User } &&
            store.Latest().Single() is { NeedsReview: true, FollowUps: [{ Text: "waiting" }] } &&
            !turn.Queue(id, "late"), "Cancellation erased an unconfirmed side effect.");
        var saved = turn.Snapshot;
        turn.Dispose();
        using var next = store.Begin(Target, "Verify", resume: saved.ConversationId, reviewedTurn: id, policy: new(FactChars: 512));
        var model = new RecordingModel([new TextDelta("ok"), new ResponseCompleted()]);
        await new AgentLoop(model, []).RunAsync(next);
        var facts = model.Requests.Single().Context.Facts;
        Expect(facts.Length <= 512 && facts.Contains("Do not replay", StringComparison.Ordinal) &&
            !facts.Contains("waiting", StringComparison.Ordinal), "Unconfirmed effects or unsent follow-up misrepresented.");
        var service = new ResponseFixture(Answer("Check the file."));
        using var http = new HttpClient(service);
        var request = model.Requests.Single() with { Policy = new(AutoCompact: false, FactChars: 512) };
        await foreach (var _ in Client(http, 1024).StreamAsync(request, CancellationToken.None)) { }
        var body = service.Requests.Single().GetProperty("input").GetRawText();
        Expect(body.Contains("VERIFY-ONLY", StringComparison.Ordinal) && body.Contains("Do not replay", StringComparison.Ordinal)
            && !body.Contains("waiting", StringComparison.Ordinal), "A small window lost safety facts or included queued text.");
    }

    private sealed class CancelDuringWrite(ConversationTurn turn) : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("write", "Lose receipt", JsonElement.Parse("{}"), MayWrite: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            return (_, token) =>
            {
                Expect(turn.Queue(context.TurnId, "waiting") && turn.Cancel(context.TurnId), "Missing queue or cancel.");
                throw new OperationCanceledException(token);
            };
        }
    }

    internal static async Task BoundedHistory()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        Guid? id = null;
        var answer = string.Concat(Enumerable.Repeat(" evidence", 2200)) + " ANSWER-END";
        const int count = 34;
        for (var number = 1; number <= count; number++)
        {
            using var current = store.Begin(Target, $"question-{number}.", resume: id);
            id = current.Snapshot.ConversationId;
            var model = new RecordingModel([new TextDelta(answer), new ResponseCompleted()]);
            var result = await new AgentLoop(model, []).RunAsync(current);
            var request = model.Requests.Single();
            Expect(result.Status == TurnStatus.Completed && request.Context.Turns.Length == Math.Min(32, number - 1) &&
                (number == 1 || request.Context.Turns[0].Message.Contains($"question-{number - 1}.", StringComparison.Ordinal)),
                "Context exceeded its budget or skipped recent messages.");
            if (number == count)
                Expect(request.Context.FirstTurn == 2, "Read past the history admission limit.");
        }

        var saved = store.Recent(id!.Value).ToArray();
        Expect(saved.Length == count && saved.All(t => t.Result.Steps.Single().Text == answer),
            "Shortening model context changed the durable history.");
        foreach (var limit in new[] { 4096, 272000 })
        {
            using var next = store.Begin(Target, "Continue", resume: id, policy: new(AutoCompact: false));
            var service = new ResponseFixture(Answer("Done."));
            using var http = new HttpClient(service);
            var loop = new AgentLoop(Client(http, limit), [])
            {
                Attachments = [new TurnAttachment.Source("source.cs", string.Concat(Enumerable.Repeat(" selected", 2000)))],
                Guidance = [new("project", "PROJECT-RULE")]
            };
            var result = await loop.RunAsync(next);
            var prepared = result.Diagnostics!.Requests.Single().Input!;
            var sent = service.Requests.Single().GetProperty("input").GetRawText();
            var part = prepared.Parts.Single(p => p.Source == InputSource.History);
            Expect(prepared.EstimatedTokens <= limit && part.Tokens > 0 && sent.Contains("question-34.", StringComparison.Ordinal)
                && sent.Contains("PROJECT-RULE", StringComparison.Ordinal) && sent.Contains("selected", StringComparison.Ordinal)
                && !sent.Contains("question-1.", StringComparison.Ordinal) &&
                sent.Contains("ANSWER-END", StringComparison.Ordinal) == (limit > 4096) &&
                part.Note!.Contains("缩短", StringComparison.Ordinal) == (limit == 4096),
                $"Wrong historical selection at {limit}: {part.Note}");
        }
        var directory = Directory.GetDirectories(files.History).Single();
        File.WriteAllText(Path.Combine(directory, $"{count + 2:D8}.json"), "{");
        try
        {
            using var unexpected = store.Begin(Target, "corrupt", resume: id);
            throw new InvalidOperationException("Accepted corrupt history.");
        }
        catch (JsonException) { }
        Expect(Directory.GetFiles(directory, "*.json").Length == count + 2, "Corrupt history was silently replaced.");

        // When the last slot was reserved for delivery, keep its handoff even in a smaller window.
        using (var prior = store.Begin(Target, "Check parser."))
        {
            id = prior.Snapshot.ConversationId;
            var longAnswer = new RecordingModel([new TextDelta(string.Concat(Enumerable.Repeat(" evidence", 5000)) +
                " Next: parser.cs:417."), new ResponseCompleted()]);
            await new AgentLoop(longAnswer, [], 1).RunAsync(prior);
        }
        using var follow = store.Begin(Target, "继续", resume: id, policy: new(AutoCompact: false));
        var endpoint = new ResponseFixture(Answer("OK."));
        using var transport = new HttpClient(endpoint);
        await new AgentLoop(Client(transport, 4096), []).RunAsync(follow);
        var handoff = endpoint.Requests.Single().GetRawText();
        Expect(handoff.Contains("Check parser.", StringComparison.Ordinal) && handoff.Contains("Next: parser.cs:417.", StringComparison.Ordinal),
            "A clipped answer lost the original task or the next location.");
    }

    internal static async Task CrashProbe()
    {
        if (!Path.GetFileName(Environment.CurrentDirectory).StartsWith("formlight-agent-", StringComparison.Ordinal))
            throw new InvalidOperationException("Expected a disposable workspace fixture.");
        var store = new ConversationStore("conversations");
        using var turn = store.Begin(Target, "Make a single change.");
        Expect(turn.Queue(turn.Snapshot.TurnId, "never-auto-send"), "Queue not saved before dispatch.");
        var model = new RecordingModel([
            .. Call("write", "{}", "append"), .. Call("later", "{}", "append"), new ResponseCompleted()
        ]);
        await new AgentLoop(model, [new FatalWrite()]).RunAsync(turn);
        throw new InvalidOperationException("Probe did not exit during dispatch.");
    }

    private sealed class FatalWrite : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("append", "Crash probe", JsonElement.Parse("{}"), MayWrite: true);

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            return (_, _) =>
            {
                File.AppendAllText("once.txt", "x");
                Environment.Exit(45);
                throw new InvalidOperationException("Unreachable.");
            };
        }
    }

    internal static async Task RestartAfterWrite(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.ExpectCrashAsync("--crash-probe", 45, token);
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        var record = store.Latest().Single();
        Expect(record.NeedsReview && record.Result.Status == TurnStatus.Interrupted && record.FollowUps is [{ Text: "never-auto-send" }] &&
            record.Result.Steps.Single().Exchanges is
                [{ Call.Id: "write", Result.Status: ToolStatus.Uncertain }, { Call.Id: "later", Result.Status: ToolStatus.Skipped }],
            "Restart failed to distinguish pending and undispatched calls.");
        var live = new TurnDetails(record, running: true);
        var restored = new TurnDetails(record);
        Expect(live.Calls is [{ Pending: true }, { Status: "等待执行", Attention: false }] &&
            restored.Calls is [{ Status: "Uncertain", Attention: true }, { Status: "Skipped" }] &&
            restored.Status == "待核实", "Display confused the active batch with an interrupted one.");
        var id = record.ConversationId;
        Reject(() => store.Begin(Target, "/compact", resume: id));
        Reject(() => store.Begin(Target, "next", resume: id));
        Reject(() => store.Begin(Target, "next", resume: id, reviewedTurn: Guid.NewGuid()));
        foreach (var other in new[]
        {
            Target with { Host = "other host" }, Target with { DirectoryId = "other" },
            Target with { RepositoryId = "other" }, Target with { Branch = "changed" },
            Target with { WorkspaceId = "other" }, Target with { Branch = null, Commit = "detached" }
        })
        {
            Reject(() => store.Begin(other, "next", resume: id, reviewedTurn: record.TurnId));
        }

        using var next = store.Begin(Target, "I verified the file. Report only.", resume: id, reviewedTurn: record.TurnId);
        var model = new RecordingModel([new TextDelta("Confirmed."), new ResponseCompleted()]);
        var result = await new AgentLoop(model, []).RunAsync(next, token);
        var request = model.Requests.Single();
        Expect(result.Status == TurnStatus.Completed && request.History.IsEmpty && request.Continuation is null &&
            request.Context.Facts.Contains("Uncertain", StringComparison.Ordinal) &&
            !request.Context.Turns[0].Message.Contains("never-auto-send", StringComparison.Ordinal) &&
            store.Recent(id).Select(r => r.Sequence).SequenceEqual([2, 1]) &&
            File.ReadAllText(Path.Combine(files.Home, "once.txt")) == "x", "Recovered state was replayed or lost.");
        next.Dispose();
        using var summary = store.Begin(Target, "/compact", resume: id);
        var service = new ResponseFixture(Answer("No work pending."));
        using var http = new HttpClient(service);
        var client = Client(http, model: "test");
        var compacted = await new AgentLoop(client, []).RunAsync(summary, token);
        Expect(compacted.Steps.Single().Compaction!.Facts.Contains("Uncertain", StringComparison.Ordinal) &&
            !service.Requests.Single().GetRawText().Contains("never-auto-send", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(files.Home, "once.txt")) == "x", "Summary lost or replayed an uncertain write.");
    }

    internal static void Reject(Func<ConversationTurn> begin)
    {
        try
        {
            using var unexpected = begin();
            throw new InvalidOperationException("Unexpected turn admission.");
        }
        catch (InvalidDataException) { }
    }
}
