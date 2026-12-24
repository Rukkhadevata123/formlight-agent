using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Components.Transcript;
using Formlight.Agent.Web.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class RecoveryChecks
{
    private static readonly WorkspaceBinding Target = new("sample", "main", "test", null, "local", "folder");

    internal static async Task FailedAdmission(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var gate = new ResponseGate(index: 2);
        var transport = new ResponseFixture(Answer("Ready"), Answer("Continued"), Answer("Queue"))
        {
            BeforeResponse = gate.BeforeResponse
        };
        await using var desk = new AgentDesk(options, transport, new Lifetime(token), NullLogger<AgentDesk>.Instance,
            (turn, _, _) => turn.Prompt == "fail" ? throw new IOException("binding failure") : null);
        Guid? id = null;
        Guid? expected = null;
        foreach (var sequence in new[] { 1, 3 })
        {
            await using var tab = desk.Updates.WatchAsync(token).GetAsyncEnumerator();
            Expect(await tab.MoveNextAsync(), "Missing subscription.");
            try
            {
                await desk.StartAsync(new("fail", "local", choice, false, id, expected, false));
                throw new InvalidOperationException("Expected initialization failure.");
            }
            catch (IOException e) when (e.Message == "binding failure") { }
            var saved = options.Home.Store.Latest().Single();
            id = saved.ConversationId;
            Expect(saved.Sequence == sequence && saved.Result.Status == TurnStatus.Interrupted && desk.Threads() is
                [{ Active: false } item] && item.LastTurn == saved.TurnId && item.Id == id && desk.Current(id.Value) is null,
                "An interrupted admission left the desk behind the durable history.");
            Expect(await tab.MoveNextAsync(), "Other tab missed the failed turn.");
            await desk.StartAsync(new("resume", "local", choice, false, id, saved.TurnId, false));
            await FinishedAsync(desk, id.Value, token);
            var latest = desk.Read(id.Value, 1).Single();
            Expect(latest.Result.Status == TurnStatus.Completed && latest.Sequence == sequence + 1,
                "Cannot continue after initialization failure.");
            expected = latest.TurnId;
        }
        Expect(transport.Requests.Count == 2, "Failed admissions reached the provider.");

        var thread = await desk.StartAsync(new("queue", "local", choice, false, id, expected, false));
        await gate.WaitAsync(token);
        Expect(desk.Queue(thread, desk.Current(thread)!.Turn.TurnId, "fail"), "Could not queue successor.");
        gate.Release();
        await FinishedAsync(desk, thread, token);
        var successor = options.Home.Store.Latest().Single();
        Expect(successor is { Sequence: 6, Prompt: "fail" } && new TurnDetails(successor).UnsentSuccessor &&
            desk.Threads().Single().LastTurn == successor.TurnId && transport.Requests.Count == 3,
            "Lost unsent successor after binding failed or sent it twice.");
    }

    internal static async Task ReadCheckpoints()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(Target, "Read");
        var current = turn.Snapshot;
        var reader = WorkspaceTools.ReadFile((path, _, _, _) =>
        {
            var durable = store.At(current.ConversationId, 1);
            Expect(turn.Snapshot.NeedsReview && !durable.NeedsReview, "Read-only dispatch forced an uncertain write checkpoint.");
            if (path == "b")
                Expect(durable.Result.Steps.Single().Exchanges[0].Result.Content == "a", "Lost the preceding receipt.");
            return Task.FromResult(new ToolResult(ToolStatus.Completed, path));
        });
        var model = new RecordingModel([.. Call("a", """{"path":"a"}"""), .. Call("b", """{"path":"b"}"""), new ResponseCompleted()],
            [new TextDelta("ok"), new ResponseCompleted()]);
        var result = await new AgentLoop(model, [reader]).RunAsync(turn);
        Expect(result.Status == TurnStatus.Completed && store.At(current.ConversationId, 1).Result.Steps[0].Exchanges
            is [{ Result.Content: "a" }, { Result.Content: "b" }], "Missing terminal receipts.");
    }

    internal static async Task FailedPublication()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        Guid id;
        using (var turn = store.Begin(Target, "first"))
        {
            id = turn.Snapshot.ConversationId;
            var path = Path.Combine(files.History, id.ToString("N"), "00000001.json");
            var before = File.ReadAllBytes(path);
            // Keep a conflicting directory at the destination. Replacement must fail on Windows and Unix.
            File.Move(path, path + ".saved");
            Directory.CreateDirectory(path);
            try
            {
                turn.Queue(turn.Snapshot.TurnId, "not published");
                throw new InvalidOperationException("Replaced a directory.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Expect(!Directory.EnumerateFiles(files.History, "*.tmp", SearchOption.AllDirectories).Any() &&
                Directory.Exists(path) && before.SequenceEqual(File.ReadAllBytes(path + ".saved")) &&
                turn.Snapshot.FollowUps.IsEmpty, "Left a temporary file or mutated the original.");
            Directory.Delete(path);
            File.Move(path + ".saved", path);
            await Finish(turn);
        }
        try
        {
            using var invalid = store.Begin(Target, "invalid", resume: id,
                policy: HarnessPolicy.Default with { Report = [new("invalid", "user", null!)] });
            throw new InvalidOperationException("Unexpected serialization success.");
        }
        catch (JsonException) { }
        Expect(!Directory.EnumerateFiles(files.History, "*.tmp", SearchOption.AllDirectories).Any() &&
            store.At(id, 1).Answer == "ok", "Serialization failure left unpublished data.");
        using (var second = store.Begin(Target, "second", resume: id))
            await Finish(second);
        using (var third = store.Begin(Target, "third", resume: id))
            await Finish(third);

        var middle = Path.Combine(files.History, id.ToString("N"), "00000002.json");
        File.WriteAllText(middle, "{");
        try
        {
            store.Fork(store.At(id, 3).Location);
            throw new InvalidOperationException("Branched from damaged history.");
        }
        catch (JsonException) { }
        Expect(File.ReadAllText(middle) == "{" && store.At(id, 1).Answer == "ok" &&
            !Directory.EnumerateDirectories(files.History, ".fork-*").Any(), "Incomplete branch or damaged source.");
    }

    internal static async Task IsolatedNotes()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var other = Target with { DirectoryId = "other" };
        var first = await Seed(Target);
        var second = await Seed(other);
        store.Remember(first.Location, MemoryScope.Workspace, "good");
        store.Remember(second.Location, MemoryScope.Workspace, "bad");
        var path = Path.Combine(files.History, second.ConversationId.ToString("N"), "manual-notes");
        var originalSecond = store.NotesForDeletion(second.ConversationId).Single();
        var forged = originalSecond with { DirectoryId = Target.DirectoryId };
        var badPath = originalSecond with { Paths = ["../outside.txt"] };
        var badStamp = originalSecond with { Paths = ["guide.txt"], FileStamps = [new("guide.txt", "not-a-sha256")] };
        var orphanStamp = originalSecond with { Paths = [], FileStamps = [new("guide.txt", new string('A', 64))] };
        foreach (var damage in new[]
        {
            "{",
            JsonSerializer.Serialize(new[] { forged }, JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new[] { badPath }, JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new[] { badStamp }, JsonSerializerOptions.Web),
            JsonSerializer.Serialize(new[] { orphanStamp }, JsonSerializerOptions.Web)
        })
        {
            File.WriteAllText(path, damage);
            var warned = false;
            Expect(store.Memories(null, Target, () => warned = true) is [{ Text: "good" }] && warned &&
                store.Memories(null, other).Length == 0 && File.ReadAllText(path) == damage,
                "One invalid sidecar contaminated another workspace.");
        }
        File.WriteAllText(path, "{");
        Reject(() => store.Delete(second.ConversationId, second.TurnId));
        Reject(() => store.UpdateMemory(second.ConversationId, originalSecond.Id, new(Enabled: false)));

        async Task<TurnRecord> Seed(WorkspaceBinding binding)
        {
            using var turn = store.Begin(binding, "note");
            await Finish(turn);
            return turn.Snapshot;
        }
    }

    internal static async Task LatestConstraint()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var policy = HarnessPolicy.Default with { FactChars = 512 };
        Guid id;
        using (var turn = store.Begin(Target, "Review", policy: policy))
        {
            id = turn.Snapshot.ConversationId;
            Expect(turn.Steer(turn.Snapshot.TurnId, "STOP-EDIT"), "Failed to seed a correction.");
            var reader = WorkspaceTools.ReadFile((_, _, _, _) => Task.FromResult(new ToolResult(ToolStatus.Completed, "data")
            {
                HistorySummary = new string('x', 720)
            }));
            var model = new RecordingModel(Operation("read_file", """{"path":"a"}"""), [new TextDelta("ok"), new ResponseCompleted()]);
            await new AgentLoop(model, [reader]).RunAsync(turn);
        }
        using (var next = store.Begin(Target, "/compact", resume: id, policy: policy))
        {
            using var http = new HttpClient(new ResponseFixture(Answer("Summary.")));
            var client = new Formlight.Agent.Models.ResponsesModelClient(http, new("https://provider.invalid/api"),
                "dummy-fixture", "fixture", 1024);
            var result = await new AgentLoop(client, []).RunAsync(next);
            var facts = result.Steps.Single().Compaction!.Facts;
            Expect(facts.Length <= 512 && facts.Contains("STOP-EDIT", StringComparison.Ordinal),
                "A receipt displaced the latest correction.");
        }
        using (var busy = store.Begin(Target, "Verify.", resume: id, policy: policy))
        {
            var engine = new RecordingModel([new TextDelta(string.Concat(Enumerable.Repeat(" long", 1800))), new ResponseCompleted()]);
            await new AgentLoop(engine, []).RunAsync(busy);
        }
        using var resume = store.Begin(Target, "Continue.", resume: id, policy: policy with { CompactAtPercent = 20 });
        var service = new ResponseFixture(Answer("Short."), Answer("Done."));
        using var transport = new HttpClient(service);
        var auto = new Formlight.Agent.Models.ResponsesModelClient(transport, new("https://provider.invalid/api"),
            "dummy-fixture", "fixture", maxInputTokens: 4096, maxOutputTokens: 1024);
        var resumed = await new AgentLoop(auto, []).RunAsync(resume);
        Expect(resumed.Steps[0].Compaction is { Manual: false, Facts.Length: <= 512 } &&
            service.Requests[1].GetRawText().Contains("STOP-EDIT", StringComparison.Ordinal),
            $"Automatic compaction lost a correction, requests={service.Requests.Count}, " +
            $"estimate={resumed.Diagnostics?.Requests[0].Input?.EstimatedTokens}, " +
            $"retained={resumed.Steps[0].Compaction?.Correction.Length}.");
    }

    private static Task<TurnResult> Finish(ConversationTurn turn)
    {
        return new AgentLoop(new RecordingModel([new TextDelta("ok"), new ResponseCompleted()]), []).RunAsync(turn);
    }
}
