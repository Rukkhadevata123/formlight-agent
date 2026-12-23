using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class CompactionChecks
{
    private static readonly WorkspaceBinding Target = new("test", "main", null, null, "local", "root");

    private static ResponsesModelClient Client(HttpClient http, int input = 8192)
    {
        return new(http, new("https://provider.invalid/api"), "dummy-fixture", "fixture", maxInputTokens: input);
    }

    private static async Task<Guid> Seed(ConversationStore store, Guid? conversation = null, string? answer = null)
    {
        using var prior = store.Begin(Target, "Keep the parser deterministic.", resume: conversation);
        var id = prior.Snapshot.TurnId;
        Expect(prior.Steer(id, "Use invariant culture."), "Cannot seed a correction.");
        var model = new RecordingModel([new TextDelta(answer ?? "Use ParseExact."), new ResponseCompleted(new(50000, 123))]);
        await new AgentLoop(model, []).RunAsync(prior);
        return prior.Snapshot.ConversationId;
    }

    private static bool IsCheckpoint(JsonElement body)
    {
        return body.GetProperty("instructions").GetString()!.Contains("conversation checkpoint", StringComparison.Ordinal)
            && !body.TryGetProperty("tools", out _);
    }

    internal static async Task Manual()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        ConversationChecks.Reject(() => store.Begin(Target, "/compact"));
        Expect(ContextCheckpoint.Focus("/compactly") is null, "Mistook a normal prompt for a command.");
        var id = await Seed(store);
        var original = File.ReadAllBytes(Path.Combine(files.History, id.ToString("N"), "00000001.json"));
        var service = new ResponseFixture(Answer("Summary one."), Answer("Summary two."), Answer("Continued."));
        using var http = new HttpClient(service);
        var loop = new AgentLoop(Client(http), [new RecordingReader()], 4, record: true);
        for (var i = 0; i < 2; i++)
        {
            using var manual = store.Begin(Target, "/compact Keep tests and paths", resume: id);
            var result = await loop.RunAsync(manual);
            Expect(result is { Status: TurnStatus.Completed, RequestNumber: 1, Steps: [{ Compaction.Manual: true }] }
                && result.Steps[0].Compaction!.ThroughTurn == i + 1 && result.TotalUsage() == (23, 7) &&
                result.Recording!.Requests[0].Replay(result.Steps[0]) == "Matched", $"No manual summary: {result.Error}");
            var body = service.Requests[i];
            var input = body.GetProperty("input").GetRawText();
            Expect(IsCheckpoint(body) && input.Contains("Keep tests and paths", StringComparison.Ordinal) &&
                input.Contains("Use invariant culture", StringComparison.Ordinal) &&
                (i == 0 || input.Contains("Summary one.", StringComparison.Ordinal)), "Wrong summary scope.");
        }
        var restarted = new ConversationStore(files.History);
        using var next = restarted.Begin(Target, "Continue.", resume: id);
        var follow = await loop.RunAsync(next);
        var sent = service.Requests[^1].GetProperty("input").GetRawText();
        Expect(follow.Status == TurnStatus.Completed && sent.Contains("Summary two.", StringComparison.Ordinal) &&
            !sent.Contains("Summary one.", StringComparison.Ordinal) && sent.Contains("Use ParseExact.", StringComparison.Ordinal) &&
            sent.Contains("Use invariant culture.", StringComparison.Ordinal) && !sent.Contains("/compact", StringComparison.Ordinal) &&
            original.SequenceEqual(File.ReadAllBytes(Path.Combine(files.History, id.ToString("N"), "00000001.json"))),
            "Summary was lost, duplicated or replaced raw history.");
    }

    internal static async Task Automatic()
    {
        // At a fixed 8192-token threshold, both 4096 and 16000-token profiles would behave incorrectly.
        Expect(!ContextCheckpoint.Due(3276, 4096) && ContextCheckpoint.Due(3277, 4096)
            && !ContextCheckpoint.Due(8192, 16000), "Expected an 80% per-input threshold.");
        foreach (var limit in new[] { 4096, 16000 })
        {
            using var files = new WorkspaceFixture();
            var store = new ConversationStore(files.History);
            var id = await Seed(store, answer: string.Concat(Enumerable.Repeat(" a", 1600)));
            await Seed(store, id, string.Concat(Enumerable.Repeat(" b", 1600)));
            using var turn = store.Begin(Target, "Continue with the parser.", resume: id);
            var service = new ResponseFixture(Answer("Short checkpoint."), Answer("Done."))
            {
                BeforeResponse = (n, _) =>
                {
                    if (limit == 4096 && n == 0)
                        Expect(turn.Steer(turn.Snapshot.TurnId, "Keep the old entry point."), "Cannot steer during compression.");
                    return Task.CompletedTask;
                }
            };
            using var http = new HttpClient(service);
            var result = await new AgentLoop(Client(http, limit), [new RecordingReader()], 4).RunAsync(turn);
            Expect(result.Status == TurnStatus.Completed, $"Automatic: {result.Error}");
            if (limit == 16000)
            {
                Expect(service.Requests.Count == 1 && !IsCheckpoint(service.Requests[0]),
                    "Cumulative billed usage triggered a summary.");
                continue;
            }
            var sent = service.Requests[^1].GetProperty("input").GetRawText();
            var checkpoint = result.Steps[0].Compaction;
            Expect(result.RequestNumber == 2 && IsCheckpoint(service.Requests[0]) &&
                checkpoint is { Manual: false, ThroughTurn: 2, ThroughStep: 0, BeforeTokens: >= 3277 }
                && result.Diagnostics!.Requests[1].Input!.EstimatedTokens < checkpoint.BeforeTokens &&
                sent.Contains("Short checkpoint.", StringComparison.Ordinal) && sent.Contains("Keep the old entry point.", StringComparison.Ordinal)
                && sent.Contains("Continue with the parser.", StringComparison.Ordinal), "Missed threshold, correction or resume.");
            Console.WriteLine($"PASS automatic compression at {checkpoint!.BeforeTokens}/{limit}, resumed at {result.Diagnostics!.Requests[1].Input!.EstimatedTokens}");
        }
    }

    internal static async Task Interruptions()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var id = await Seed(store);
        var reader = new RecordingReader();
        ConversationTurn? active = null;
        var delta = Event(new { type = "response.output_text.delta", delta = "unconfirmed summary" });
        var service = new ResponseFixture(Answer("Saved."), ToolStream("forbidden", "read_file", """{"path":"first"}"""),
            delta, Answer("Cancelled."), Answer("OK."))
        {
            BeforeResponse = (number, _) =>
            {
                if (number == 3)
                    Expect(active!.Cancel(active.Snapshot.TurnId), "Cannot cancel compaction.");
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(service);
        var loop = new AgentLoop(Client(http), [reader]);
        foreach (var expected in new[] { TurnStatus.Completed, TurnStatus.InvalidResponse, TurnStatus.Interrupted, TurnStatus.Cancelled })
        {
            using var turn = store.Begin(Target, "/compact", resume: id);
            active = turn;
            var result = await loop.RunAsync(turn);
            Expect(result.Status == expected && (expected == TurnStatus.Completed || result.Steps.IsEmpty),
                $"Expected {expected}, got {result.Status}.");
        }
        using var next = store.Begin(Target, "Continue.", resume: id);
        await loop.RunAsync(next);
        var text = service.Requests[^1].GetProperty("input").GetRawText();
        Expect(reader.Started.Count == 0 && text.Contains("Saved.", StringComparison.Ordinal) &&
            !text.Contains("unconfirmed summary", StringComparison.Ordinal) && !text.Contains("Cancelled.", StringComparison.Ordinal),
            "An incomplete summary was installed or invoked a tool.");
    }

    internal static async Task Overflow()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var id = await Seed(store, answer: string.Concat(Enumerable.Repeat(" a", 1700)));
        await Seed(store, id, string.Concat(Enumerable.Repeat(" b", 1700)));
        var service = new ResponseFixture(Answer(string.Concat(Enumerable.Repeat(" 大", 1900))));
        using var http = new HttpClient(service);
        using var turn = store.Begin(Target, string.Concat(Enumerable.Repeat(" c", 2300)), resume: id);
        var result = await new AgentLoop(Client(http, 4096), []).RunAsync(turn);
        Expect(result is { Status: TurnStatus.InvalidResponse, RequestNumber: 2, Steps: [{ Compaction.Manual: false }] } &&
            service.Requests.Count == 1 && IsCheckpoint(service.Requests[0]) && result.Error!.Contains("4096", StringComparison.Ordinal),
            "An oversized rebuilt input reached the provider or caused another compression.");
    }

    internal static async Task RetainedBatch()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(session.Target, "Edit.", editing: true);
        var decl = "*** Begin Patch\n*** Add File: edited.txt\n+fixed\n*** End Patch";
        var reads = Enumerable.Range(0, 6).Select(i => Function($"r{i}", "read_file", """{"path":"guide.txt"}""")).ToArray();
        var stream = string.Concat(reads.Select((read, i) => Start(i, $"r{i}") + Finish(i, read))) + Completed(reads);
        var calls = 0;
        var preview = Guid.Empty;
        var service = new ResponseFixture
        {
            Respond = body =>
            {
                var input = body.GetProperty("input");
                switch (++calls)
                {
                    case 1:
                        return ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch = decl }));
                    case 2:
                        preview = JsonElement.Parse(LastOutput(input)).GetProperty("callId").GetGuid();
                        return stream;
                    case 3:
                        return Answer("Original preview still pending.");
                    case 4:
                        return ToolStream("commit", "commit_patch", Commit(preview));
                    default:
                        return Answer("Done.");
                }
            }
        };
        var requested = false;
        using var http = new HttpClient(service);
        var loop = new AgentLoop(Client(http, 16000), WorkspaceTools.Create(session, true), 5);
        loop.Progress += (number, _) =>
        {
            if (number == 2 && !requested && turn.Snapshot.Result.Steps.LastOrDefault()?.Exchanges.LastOrDefault()?.Result.Status == ToolStatus.Completed
                && turn.Snapshot.Result.Steps.Length == 2)
            {
                requested = turn.Steer(turn.Snapshot.TurnId, "/compact Keep edited.txt");
            }
        };
        var result = await loop.RunAsync(turn);
        Expect(result is { Status: TurnStatus.Completed, RequestNumber: 5, Evidence.Commits: 1 } &&
            result.Steps[2].Compaction is { ThroughStep: 1, Manual: true } && IsCheckpoint(service.Requests[2]) &&
            File.ReadAllText(Path.Combine(files.First, "edited.txt")) == "fixed\n", $"Lost a live preview: {result.Error}");
        var resumed = service.Requests[3].GetProperty("input");
        var ids = resumed.EnumerateArray().Where(i => i.TryGetProperty("call_id", out _)).Select(i => i.GetProperty("call_id").GetString());
        var expected = Enumerable.Range(0, 6).Select(i => $"r{i}").ToArray();
        Expect(ids.SequenceEqual(expected.Concat(expected)) && resumed.GetRawText().Contains(preview.ToString(), StringComparison.Ordinal)
            && !resumed.GetRawText().Contains("*** Begin Patch", StringComparison.Ordinal) &&
            service.Requests[^1].GetRawText().Contains("Committed", StringComparison.Ordinal), "Broken pairs after compaction.");
    }
}
