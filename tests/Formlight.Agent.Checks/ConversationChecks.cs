using System.Diagnostics;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Components;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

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
        Expect(result.Status == TurnStatus.Completed && result.Steps[0].Exchanges is
            [{ Result.Status: ToolStatus.Completed }, { Result.Status: ToolStatus.Skipped }],
            "Lost the active call or dispatched past the correction.");
        var input = fixture.Requests[1].GetProperty("input");
        Expect(input.GetArrayLength() == 6 && input[4].GetProperty("call_id").GetString() == "b" &&
            input[5].GetProperty("role").GetString() == "user" &&
            input[5].GetRawText().Contains("Stop after first.", StringComparison.Ordinal),
            "The correction must follow both paired results.");
        Expect(!turn.Steer(id, "late") && !turn.Cancel(id) &&
            store.Latest().Single().Instructions is [{ RequestNumber: 2, Text: "Stop after first." }],
            "Accepted late input or lost the correction.");
    }

    internal static async Task ReadDuringCheckpoint()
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
        var result = await new AgentLoop(model, []).RunAsync(current);
        using var original = JsonDocument.Parse(reader);
        Expect(original.RootElement.GetProperty("result").GetProperty("requestNumber").GetInt32() == 0 &&
            view.Current.Result.RequestNumber == 0 && result.Status == TurnStatus.Completed &&
            store.Recent(id).First().Result.Status == TurnStatus.Completed, "Open reader blocked or changed a checkpoint.");
    }

    internal static async Task BoundedHistory()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        Guid? id = null;
        var answer = new string('x', 20000);
        for (var number = 1; number <= 10; number++)
        {
            using var current = store.Begin(Target, $"question-{number}.", resume: id);
            id = current.Snapshot.ConversationId;
            var model = new RecordingModel([new TextDelta(answer), new ResponseCompleted()]);
            var result = await new AgentLoop(model, []).RunAsync(current);
            var request = model.Requests.Single();
            Expect(result.Status == TurnStatus.Completed && request.PriorContext.Length <= 12 * 1024 &&
                (number == 1 || request.PriorContext.Contains($"question-{number - 1}.", StringComparison.Ordinal)),
                "Context exceeded its budget or skipped recent messages.");
            if (number == 10)
                Expect(!request.PriorContext.Contains("question-1.", StringComparison.Ordinal), "Unexpected old context.");
        }

        var saved = store.Recent(id!.Value).ToArray();
        Expect(saved.Length == 10 && saved.All(t => t.Result.Steps.Single().Text == answer),
            "Shortening model context changed the durable history.");
        var directory = Directory.GetDirectories(files.History).Single();
        File.WriteAllText(Path.Combine(directory, "00000010.json"), "{");
        try
        {
            using var unexpected = store.Begin(Target, "corrupt", resume: id);
            throw new InvalidOperationException("Accepted corrupt history.");
        }
        catch (JsonException) { }
        Expect(Directory.GetFiles(directory, "*.json").Length == 10, "Corrupt history was silently replaced.");
    }

    internal static async Task CrashProbe()
    {
        if (!Path.GetFileName(Environment.CurrentDirectory).StartsWith("formlight-agent-", StringComparison.Ordinal))
            throw new InvalidOperationException("Expected a disposable workspace fixture.");
        var store = new ConversationStore("conversations");
        using var turn = store.Begin(Target, "Make a single change.");
        var model = new RecordingModel([
            .. Call("write", "{}", "append"), .. Call("later", "{}", "append"), new ResponseCompleted()
        ]);
        await new AgentLoop(model, [new FatalWrite()]).RunAsync(turn);
        throw new InvalidOperationException("Probe did not exit during dispatch.");
    }

    private sealed class FatalWrite : IAgentTool
    {
        public ToolDefinition Definition { get; } = new("append", "Crash probe", JsonElement.Parse("{}"), MayWrite: true);

        public ToolOperation Prepare(JsonElement arguments)
        {
            return (_, _) =>
            {
                File.AppendAllText("once.txt", "x");
                Environment.Exit(45);
                throw new InvalidOperationException("Unreachable.");
            };
        }
    }

    internal static async Task RestartAfterWrite()
    {
        using var files = new WorkspaceFixture();
        var child = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(ConversationChecks).Assembly.Location, "--crash-probe" },
            WorkingDirectory = files.Home,
            CreateNoWindow = true,
            InheritedHandles = []
        };
        var status = await Process.RunAsync(child);
        Expect(status.ExitCode == 45, $"Unexpected child exit: {status.ExitCode}.");
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        var record = store.Latest().Single();
        Expect(record.NeedsReview && record.Result.Status == TurnStatus.Interrupted &&
            record.Result.Steps.Single().Exchanges is
                [{ Call.Id: "write", Result.Status: ToolStatus.Uncertain }, { Call.Id: "later", Result.Status: ToolStatus.Skipped }],
            "Restart failed to distinguish pending and undispatched calls.");
        var live = new TurnDetails(record, running: true);
        var restored = new TurnDetails(record);
        Expect(live.Calls is [{ Pending: true }, { Status: "等待执行", Attention: false }] &&
            restored.Calls is [{ Status: "Uncertain", Attention: true }, { Status: "Skipped" }] &&
            restored.Status == "待核实", "Display confused the active batch with an interrupted one.");
        var id = record.ConversationId;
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
        var result = await new AgentLoop(model, []).RunAsync(next);
        var request = model.Requests.Single();
        Expect(result.Status == TurnStatus.Completed && request.History.IsEmpty && request.Continuation is null &&
            request.PriorContext.Contains("Uncertain", StringComparison.Ordinal) &&
            store.Recent(id).Select(r => r.Sequence).SequenceEqual([2, 1]) &&
            File.ReadAllText(Path.Combine(files.Home, "once.txt")) == "x", "Recovered state was replayed or lost.");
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
