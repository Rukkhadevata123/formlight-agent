using Formlight.Agent.Core;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class PlanChecks
{
    internal const string Draft = """
        {"goal":"Inspect guide","acceptance":"Verify the entry point","steps":[{"id":"read","description":"Read guide.txt","status":"Pending"},{"id":"verify","description":"Check entry point","status":"Pending"}]}
        """;
    internal const string Done = """
        {"goal":"Inspect guide","acceptance":"Verify the entry point","steps":[{"id":"read","description":"Read guide.txt","status":"Completed"},{"id":"verify","description":"Check entry point","status":"Blocked","note":"No test was run"}]}
        """;

    internal static async Task PlanLifecycle(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var transport = new ResponseFixture(ToolStream("plan", "update_plan", Draft), Answer("Confirm the plan."),
            ToolStream("progress", "update_plan", Done), Answer("Reported progress, no verification."));
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("Make a plan", "local", choice, false, null, null, false, Planning: true));
        await FinishedAsync(desk, id, token);
        var first = options.Home.Store.Recent(id).First();
        Expect(first is { Planning: true, Result.Status: TurnStatus.Completed, Plan.Status: PlanStatus.Draft } &&
            first.Plan!.Steps.Length == 2 && first.Plan.RemainingRequests == TaskPlan.DefaultBudget - 2,
            "Plan was not persisted or budget accounting was incorrect.");
        var names = transport.Requests[0].GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Expect(names.Contains("update_plan") && names.Contains("read_file") &&
            !names.Any(n => n is "bash" or "apply_patch" or "commit_patch" or "start_job"), "Planning exposed a write or execution grant.");
        var oldVersion = first.Plan!.Version;
        var edit = new Submission("Implement", "local", choice, true, id, first.TurnId, false);
        await RejectAsync(() => desk.StartAsync(edit));
        desk.ChangePlan(id, first.TurnId, oldVersion, PlanStatus.Paused);
        var paused = options.Home.Store.Recent(id).First();
        using var goalOutput = new StringWriter();
        using var goalError = new StringWriter();
        using var http = new HttpClient(new ResponseFixture());
        var cli = new Formlight.Agent.Cli.AskCommand(http);
        Expect(await cli.RunAsync(["goal", id.ToString(), "--settings", files.Settings], goalOutput, goalError, token) == 0 &&
            goalOutput.ToString().Contains(paused.Plan!.Version.ToString(), StringComparison.Ordinal), "CLI lost the goal version.");
        Expect(await cli.RunAsync(["plan", "--approve-plan", paused.Plan!.Version.ToString(), "Plan"], goalOutput, goalError, token) == 2,
            "CLI accepted approval outside an editing continuation.");
        Expect(paused.Plan is { Status: PlanStatus.Paused } && paused.Plan.Version != oldVersion, "Pause did not persist.");
        await RejectAsync(() => desk.StartAsync(edit with { PlanApproval = oldVersion }));
        Reject(() => desk.ChangePlan(id, first.TurnId, oldVersion, PlanStatus.Cleared));
        Expect(transport.Requests.Count == 2, "Unconfirmed execution reached the provider.");
        await desk.StartAsync(edit with { PlanApproval = paused.Plan!.Version });
        await FinishedAsync(desk, id, token);
        var final = options.Home.Store.Recent(id).First();
        Expect(final is { Editing: true, Plan.Status: PlanStatus.Paused, Result.Status: TurnStatus.Completed } &&
            final.Plan!.Steps[0].Status == PlanStepStatus.Completed && final.Plan.Steps[1].Status == PlanStepStatus.Blocked &&
            final.Plan.RemainingRequests == TaskPlan.DefaultBudget - 4 &&
            final.Result.Evidence is { Passed: 0, Commits: 0 }, "Progress was lost or mistaken for verification.");
        Expect(transport.Requests[2].GetProperty("tools").EnumerateArray().Any(t => t.GetProperty("name").ValueEquals("commit_patch")) &&
            Guidance(transport.Requests[2]).Contains("Verify the entry point", StringComparison.Ordinal),
            "Approved edit lost its grants or checklist.");
        desk.ChangePlan(id, final.TurnId, final.Plan!.Version, PlanStatus.Cleared);
        Expect(options.Home.Store.Recent(id).First().Plan?.Status == PlanStatus.Cleared, "Goal not cleared.");
    }

    internal static async Task ChineseReceipts(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        const string plan = """{"goal":"检查入口","acceptance":"验证结果","steps":[{"id":"read","description":"读取源码","status":"Pending"}]}""";
        const string question = """{"question":"选择配置","options":["调试","发布"],"blocking":false}""";
        File.WriteAllText(Path.Combine(files.First, "chinese.txt"), "中文源码");
        var transport = new ResponseFixture(ToolStream("plan", "update_plan", plan), Answer("Plan ready."),
            ToolStream("ask", "ask_user", question), ToolStream("read", "read_file", """{"path":"chinese.txt"}"""), Answer("Done."));
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("Make a plan", "local", choice, false, null, null, false, Planning: true));
        await FinishedAsync(desk, id, token);
        var other = await desk.StartAsync(new("Investigate", "local", choice, false, null, null, false));
        await FinishedAsync(desk, other, token);
        var planOutput = LastOutput(transport.Requests[1].GetProperty("input"));
        var questionOutput = LastOutput(transport.Requests[3].GetProperty("input"));
        var readOutput = LastOutput(transport.Requests[4].GetProperty("input"));
        Expect(planOutput.Contains("检查入口", StringComparison.Ordinal) &&
            Guidance(transport.Requests[1]).Contains("读取源码", StringComparison.Ordinal) &&
            questionOutput.Contains("选择配置", StringComparison.Ordinal) &&
            Guidance(transport.Requests[3]).Contains("发布", StringComparison.Ordinal) &&
            readOutput.Contains("中文源码", StringComparison.Ordinal),
            "Nested model JSON escaped ordinary Chinese text.");
        var planReceipt = options.Home.Store.Recent(id).Single().Result.Steps[0].Exchanges.Single().Result.Content;
        var receipts = options.Home.Store.Recent(other).Single().Result.Steps.SelectMany(s => s.Exchanges).ToArray();
        Expect(planReceipt.Contains("验证结果", StringComparison.Ordinal) &&
            receipts[0].Result.Content.Contains("调试", StringComparison.Ordinal) &&
            receipts[1].Result.Content.Contains("中文源码", StringComparison.Ordinal),
            "Tool receipt JSON escaped ordinary Chinese text.");
    }

    internal static async Task PlanRejectsWrites(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var transport = new ResponseFixture(ToolStream("write", "bash", """{"command":"echo wrong > forbidden.txt"}"""));
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("Do not write", "local", choice, false, null, null, false, Planning: true));
        await FinishedAsync(desk, id, token);
        var record = options.Home.Store.Recent(id).First();
        Expect(record.Result.Status != TurnStatus.Completed && !File.Exists(Path.Combine(files.First, "forbidden.txt")),
            "Planning executed an unregistered command.");
    }

    internal static Task PlanRecovery()
    {
        using var files = new WorkspaceFixture();
        var target = new WorkspaceBinding("local", "main", "main", null, "local", "folder");
        var store = new ConversationStore(files.History);
        Guid id, version, last;
        PlanStep[] steps = [new("read", "Read source", PlanStepStatus.Pending)];
        using (var turn = store.Begin(target, "Plan", planning: true, requestLimit: 6))
        {
            id = turn.Snapshot.ConversationId;
            last = turn.Snapshot.TurnId;
            var plan = turn.UpdatePlan(last, "Inspect", "Verify", [.. steps]);
            version = plan.Version;
            Expect(turn.UpdatePlan(last, "Inspect", "Verify", [.. steps]).Version == version, "Identical progress changed the approval version.");
            Reject(() => turn.UpdatePlan(last, "Inspect", "Verify", [new("read", "Read source", PlanStepStatus.Blocked)]));
            Reject(() => turn.UpdatePlan(last, "Inspect", "Verify", [.. steps, .. steps]));
        }
        store = new ConversationStore(files.History);
        var reopened = store.Recent(id).First();
        Expect(reopened is { Result.Status: TurnStatus.Interrupted, Plan.RemainingRequests: 90 } && reopened.Plan.Version == version,
            "A stopped host lost the goal or refunded an unknown reservation.");
        Reject(() => store.Begin(target with { DirectoryId = "replacement" }, "Edit", editing: true, resume: id,
            expectedLastTurn: last, planApproval: version, requestLimit: 8));
        Reject(() => store.Begin(target with { Branch = "other" }, "Edit", editing: true, resume: id,
            expectedLastTurn: last, planApproval: version, requestLimit: 8));
        using (var edit = store.Begin(target, "Edit", editing: true, resume: id,
            expectedLastTurn: last, planApproval: version, requestLimit: 8))
        {
            last = edit.Snapshot.TurnId;
            version = edit.Snapshot.Plan!.Version;
            Reject(() => edit.UpdatePlan(last, "Different goal", "Verify", [.. steps]));
            Reject(() => edit.UpdatePlan(last, "Inspect", "Verify", [new("other", "Read source", PlanStepStatus.Pending)]));
            Reject(() => store.ChangePlan(id, last, version, PlanStatus.Cleared));
            var changed = edit.UpdatePlan(last, "Inspect", "Verify", [steps[0] with { Status = PlanStepStatus.Completed }]);
            version = changed.Version;
        }
        var after = new ConversationStore(files.History);
        Expect(after.Recent(id).First().Plan is { RemainingRequests: 82, Status: PlanStatus.Active }, "Interrupted execution lost progress or reservation.");
        Reject(() => after.Begin(target, "Resume", editing: true, resume: id, requestLimit: 8));
        var cleared = after.ChangePlan(id, last, version, PlanStatus.Cleared);
        Expect(cleared.Plan is { Status: PlanStatus.Cleared } && cleared.Plan.Version != version, "Clearing did not invalidate approval.");
        return Task.CompletedTask;
    }

    internal static async Task PlanInterruptedAfterWrite(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var gate = new ResponseGate(index: 4);
        var sent = 0;
        var transport = new ResponseFixture
        {
            BeforeResponse = gate.BeforeResponse,
            Respond = body => sent++ switch
            {
                0 => ToolStream("draft", "update_plan", Draft),
                1 => Answer("Confirm."),
                2 => ToolStream("preview", "apply_patch", System.Text.Json.JsonSerializer.Serialize(new
                {
                    patch = "*** Begin Patch\n*** Add File: once.txt\n+one write\n*** End Patch"
                })),
                3 => CommitPreview(body.GetProperty("input")),
                _ => Answer("Do not replay.")
            }
        };
        Guid id;
        Guid version;
        await using (var desk = Open(options, transport, token))
        {
            id = await desk.StartAsync(new("Plan", "local", choice, false, null, null, false, Planning: true));
            await FinishedAsync(desk, id, token);
            var planned = options.Home.Store.Recent(id).First();
            await desk.StartAsync(new("Implement", "local", choice, true, id, planned.TurnId, false, PlanApproval: planned.Plan!.Version));
            await gate.WaitAsync(token);
            var running = desk.Current(id)!.Turn;
            Expect(File.ReadAllText(Path.Combine(files.First, "once.txt")).Trim() == "one write", "Approved patch was not written.");
            Expect(desk.Queue(id, running.TurnId, "do not auto-send") && desk.Interrupt(id, running.TurnId, null), "Could not pause implementation.");
            gate.Release();
            await FinishedAsync(desk, id, token);
            var stopped = options.Home.Store.Recent(id).First();
            Expect(stopped is { Plan.Status: PlanStatus.Paused, Result.Status: TurnStatus.Cancelled, Result.Evidence.Commits: 1 } &&
                stopped.FollowUps is [{ Text: "do not auto-send" }] && !stopped.NeedsReview, "Cancellation lost confirmed write or goal progress.");
            version = stopped.Plan!.Version;
        }
        var reopened = await WebOptions.LoadAsync(["--settings", files.Settings, "--root", files.First], token);
        var resume = new ResponseFixture(Answer("Rechecked. No writes."));
        await using var restarted = Open(reopened, resume, token);
        var previous = reopened.Home.Store.Recent(id).First();
        Expect(previous.Plan?.Version == version && previous.Result.Evidence?.Commits == 1, "Restart lost the confirmed receipt.");
        await RejectAsync(() => restarted.StartAsync(new("Resume", "local", choice, true, id, previous.TurnId, false)));
        await restarted.StartAsync(new("Resume", "local", choice, true, id, previous.TurnId, false, PlanApproval: version));
        await FinishedAsync(restarted, id, token);
        Expect(resume.Requests.Count == 1 && File.ReadAllText(Path.Combine(files.First, "once.txt")).Trim() == "one write" &&
            reopened.Home.Store.Recent(id).First().Result.Evidence is { Commits: 0, Passed: 0 }, "Resumption replayed the earlier write or claimed verification.");
    }

    internal static async Task PlanAdmissionFailure(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var transport = new ResponseFixture(
            ToolStream("plan", "update_plan", Draft), Answer("Confirm."),
            ToolStream("progress", "update_plan", Done), Answer("First edit done."),
            Answer("Recovered edit done."));
        await using var desk = new AgentDesk(options, transport, new Lifetime(token),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentDesk>.Instance,
            (turn, _, _) => turn.Prompt == "Fail binding" ? throw new IOException("binding failure") : null);

        // 1. Pre-Begin rejection (missing skill) must not advance history, consume plan budget, or activate the draft.
        var id = await desk.StartAsync(new("Make a plan", "local", choice, false, null, null, false, Planning: true));
        await FinishedAsync(desk, id, token);
        var draft = options.Home.Store.Recent(id).First();
        var draftVersion = draft.Plan!.Version;
        Expect(draft is { Sequence: 1, Plan: { Status: PlanStatus.Draft, RemainingRequests: TaskPlan.DefaultBudget - 2 } },
            "Unexpected initial draft state.");
        try
        {
            await desk.StartAsync(new("Implement", "local", choice, true, id, draft.TurnId, false,
                Inputs: new() { Skills = ["missing-skill"] }, PlanApproval: draftVersion));
            throw new InvalidOperationException("Missing skill was admitted.");
        }
        catch (InvalidDataException e) when (e.Message.Contains("missing-skill", StringComparison.Ordinal)) { }

        var afterMissing = options.Home.Store.Recent(id).First();
        Expect(afterMissing.TurnId == draft.TurnId && afterMissing.Sequence == 1 &&
            afterMissing.Plan is { Status: PlanStatus.Draft, RemainingRequests: TaskPlan.DefaultBudget - 2 } &&
            afterMissing.Plan.Version == draftVersion &&
            transport.Requests.Count == 2 && desk.Current(id) is null,
            $"Missing skill corrupted plan state: seq={afterMissing.Sequence} status={afterMissing.Plan?.Status} remaining={afterMissing.Plan?.RemainingRequests} wire={transport.Requests.Count}");

        // Valid resubmission consumes only actual requests, and the original draft version cannot be reused.
        await desk.StartAsync(new("Implement", "local", choice, true, id, draft.TurnId, false, PlanApproval: draftVersion));
        await FinishedAsync(desk, id, token);
        var paused = options.Home.Store.Recent(id).First();
        var pausedVersion = paused.Plan!.Version;
        Expect(paused is { Sequence: 2, Plan: { Status: PlanStatus.Paused, RemainingRequests: TaskPlan.DefaultBudget - 4 } } &&
            pausedVersion != draftVersion && transport.Requests.Count == 4,
            "Valid resubmission did not settle actual request usage.");
        await RejectAsync(() => desk.StartAsync(new("Replay old approval", "local", choice, true, id, paused.TurnId, false,
            PlanApproval: draftVersion)));

        // 2. Post-Begin, pre-Run persisted rejection must roll back the reservation once and recover Web from disk.
        try
        {
            await desk.StartAsync(new("Fail binding", "local", choice, true, id, paused.TurnId, false, PlanApproval: pausedVersion));
            throw new InvalidOperationException("Expected binding failure.");
        }
        catch (IOException e) when (e.Message == "binding failure") { }

        var persisted = options.Home.Store.Recent(id).First();
        var reopened = new Formlight.Agent.Hosting.AgentHome(files.Settings).Store.Recent(id).First();
        var webRecord = desk.Read(id, 3).Last();
        var thread = desk.Threads().Single(t => t.Id == id);
        Expect(persisted is { Sequence: 3, Result: { Status: TurnStatus.Interrupted, RequestNumber: 0 }, PlanReservation: 0 } &&
            persisted.Plan is { Status: PlanStatus.Paused, RemainingRequests: TaskPlan.DefaultBudget - 4 } &&
            persisted.Plan.Version != pausedVersion &&
            reopened.Plan is { Status: PlanStatus.Paused, RemainingRequests: TaskPlan.DefaultBudget - 4 } &&
            reopened.Plan.Version == persisted.Plan.Version &&
            reopened.Plan.Steps.SequenceEqual(persisted.Plan.Steps) &&
            webRecord.Plan?.Version == persisted.Plan.Version &&
            webRecord.Plan?.Status == PlanStatus.Paused &&
            webRecord.Plan?.RemainingRequests == TaskPlan.DefaultBudget - 4 &&
            thread.LastTurn == persisted.TurnId && !thread.Active && desk.Current(id) is null &&
            transport.Requests.Count == 4,
            $"Post-Begin failure leaked budget or left stale Web state: status={persisted.Plan?.Status} remaining={persisted.Plan?.RemainingRequests} reservation={persisted.PlanReservation}");

        // Stale approval is rejected; confirming the fresh version after rollback runs normally and deducts 1 request.
        await RejectAsync(() => desk.StartAsync(new("Stale after rollback", "local", choice, true, id, persisted.TurnId, false,
            PlanApproval: pausedVersion)));
        await desk.StartAsync(new("Continue after rollback", "local", choice, true, id, persisted.TurnId, false,
            PlanApproval: persisted.Plan!.Version));
        await FinishedAsync(desk, id, token);
        var final = options.Home.Store.Recent(id).First();
        Expect(final is { Sequence: 4, Result.Status: TurnStatus.Completed, Plan: { Status: PlanStatus.Paused, RemainingRequests: TaskPlan.DefaultBudget - 5 } } &&
            transport.Requests.Count == 5,
            $"Recovery edit deducted wrong budget: remaining={final.Plan?.RemainingRequests}");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted an invalid plan grant.");
    }
}
