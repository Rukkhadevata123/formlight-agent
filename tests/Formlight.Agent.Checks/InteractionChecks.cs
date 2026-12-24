using Formlight.Agent.Core;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class InteractionChecks
{
    internal const string Blocking = """{"question":"Choose the target","options":["alpha","beta"],"blocking":true}""";
    internal const string Independent = """{"question":"Which label?","options":[],"blocking":false}""";

    internal static async Task QuestionLifecycle(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var ask = Function("question", "ask_user", Blocking);
        var write = Function("forbidden", "bash", """{"command":"touch forbidden.txt"}""");
        var fixture = new ResponseFixture(Start(0, "question", "ask_user") + Finish(0, ask) +
            Start(1, "forbidden", "bash") + Finish(1, write) + Completed(ask, write));
        Guid id;
        Guid questionId;
        Guid turnId;
        await using (var desk = Open(options, fixture, token))
        {
            id = await desk.StartAsync(new("Investigate", "local", choice, true, null, null, false));
            await FinishedAsync(desk, id, token);
            var saved = options.Home.Store.Recent(id).First();
            Expect(saved.Result.Status == TurnStatus.WaitingForUser && saved.Questions.Length == 1 &&
                saved.Questions[0].Pending && !saved.NeedsReview && !File.Exists(Path.Combine(files.First, "forbidden.txt")) &&
                fixture.Requests.Count == 1, "Blocking question did not stop at a safe boundary.");
            Expect(!options.Workspaces.Find("local")!.Slot!.InUse, "Waiting held a workspace lease.");
            questionId = saved.Questions[0].Id;
            turnId = saved.TurnId;
        }
        var next = new ResponseFixture(Answer("Resumed with beta."));
        await using var reopened = Open(options, next, token);
        Reject(() => reopened.ResolveQuestion(id, turnId, questionId, "invalid"));
        Expect(reopened.ResolveQuestion(id, turnId, questionId, "beta"), "Question was not recoverable.");
        Reject(() => reopened.ResolveQuestion(id, turnId, questionId, "alpha"));
        await reopened.StartAsync(new("Continue", "local", choice, true, id, turnId, false));
        await FinishedAsync(reopened, id, token);
        var final = options.Home.Store.Recent(id).First();
        Expect(final.Questions is [{ Answer: "beta", DeliveredRequest: 1 }] &&
            final.Questions[0].Id == questionId && Guidance(next.Requests.Single()).Contains("beta", StringComparison.Ordinal),
            "Resolution was not delivered as the same structured question.");
    }

    internal static async Task QuestionAndQueue(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var gate = new ResponseGate(1);
        var fixture = new ResponseFixture(ToolStream("ask", "ask_user", Independent), Answer("Independent work done."), Answer("Received answer."))
        {
            BeforeResponse = gate.BeforeResponse
        };
        await using var desk = Open(options, fixture, token);
        var id = await desk.StartAsync(new("Investigate", "local", choice, false, null, null, false));
        await gate.WaitAsync(token);
        var record = desk.Current(id)!.Turn;
        Expect(record.Questions is [{ Pending: true, Blocking: false }], "Nonblocking question did not permit independent request.");
        Expect(desk.Queue(id, record.TurnId, "first") && desk.Queue(id, record.TurnId, "second"), "Queue failed.");
        var queued = desk.Current(id)!.Turn;
        var first = queued.FollowUps[0].Id;
        var second = queued.FollowUps[1].Id;
        Expect(desk.EditQueue(id, record.TurnId, queued.QueueVersion, second, "edited second", -1), "Queue update failed.");
        Expect(!desk.EditQueue(id, record.TurnId, queued.QueueVersion, first, "stale", 0), "Stale queue revision accepted.");
        var updated = desk.Current(id)!.Turn;
        Expect(updated.FollowUps is [{ Text: "edited second" }, { Text: "first" }] && updated.FollowUps[0].Id == second,
            "Queue lost stable identity or ordering.");
        Expect(desk.Withdraw(id, record.TurnId, first) == "first" && desk.Withdraw(id, record.TurnId, second) == "edited second", "Withdrawal failed.");
        var question = record.Questions.Single();
        Expect(desk.ResolveQuestion(id, record.TurnId, question.Id, "selected-label"), "Active question answer rejected.");
        Expect(!desk.ResolveQuestion(id, record.TurnId, question.Id, "duplicate"), "Double answer accepted.");
        gate.Release();
        await FinishedAsync(desk, id, token);
        var final = options.Home.Store.Recent(id).First();
        Expect(final.Questions is [{ Answer: "selected-label", DeliveredRequest: 3 }] &&
            fixture.Requests.Count == 3 && !Guidance(fixture.Requests[1]).Contains("selected-label", StringComparison.Ordinal) &&
            Guidance(fixture.Requests[2]).Contains("selected-label", StringComparison.Ordinal), "Answer crossed the wrong request boundary.");
    }

    internal static async Task JobContinuation(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var fixture = new ResponseFixture(
            Integration.JobChecks.StartJob("while [ ! -f release ]; do sleep 0.1; done; printf done > result.txt", null),
            Answer("Build accepted."), ToolStream("status", "job_status", "{}"), Answer("Build checked."));
        await using var desk = Open(options, fixture, token);
        var id = await desk.StartAsync(new("Build", "local", choice, true, null, null, false, AutoJobContinue: true));
        await FinishedAsync(desk, id, token);
        var origin = options.Home.Store.Recent(id).First();
        var op = origin.Result.Steps[0].Exchanges[0].Call.OperationId!.Value;
        var job = desk.Jobs.Read(id, op)!;
        File.WriteAllText(Path.Combine(files.First, "release"), "");
        await WaitAsync(desk, () => options.Home.Store.Recent(id).First().AutomaticJob == job.JobId && desk.Current(id) is null, token);
        var final = options.Home.Store.Recent(id).First();
        Expect(final.Result.Status == TurnStatus.Completed && final.RequestLimit == Math.Min(choice.MaxRequests, origin.RequestLimit - origin.Result.RequestNumber) &&
            final.JobEvents is [{ DeliveredRequest: 1 }] && final.JobEvents[0].JobId == job.JobId && fixture.Requests.Count == 4,
            "Automatic successor lost event, request budget, or result.");
        var names = fixture.Requests[2].GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Expect(names.Contains("job_status") && !names.Any(n => n is "bash" or "start_job" or "apply_patch" or "commit_patch" or "ask_user"),
            "Automatic successor granted execution or new questions.");
        Expect(File.ReadAllText(Path.Combine(files.First, "result.txt")) == "done" && desk.Jobs.Read(id, op) is { Active: false, ExitCode: 0 },
            "Job was not durably finalized before continuation.");
    }

    internal static async Task JobEventActiveAndBudget(CancellationToken token)
    {
        foreach (var exhausted in new[] { false, true })
        {
            using var files = new WorkspaceFixture();
            var options = await ConfigureLocalAsync(files, token);
            var choice = options.Providers.Choices().Single();
            if (exhausted)
            {
                options.Providers.SetLimits(choice, choice.MaxInputTokens, choice.MaxOutputTokens, choice.Timeouts, 2, null);
                choice = options.Providers.Choices().Single();
            }
            var gate = new ResponseGate(1);
            var fixture = new ResponseFixture(
                Integration.JobChecks.StartJob("while [ ! -f release ]; do sleep 0.1; done; printf done", null),
                Answer("Independent work done."), Answer("Job result received."))
            {
                BeforeResponse = gate.BeforeResponse
            };
            await using var desk = Open(options, fixture, token);
            var id = await desk.StartAsync(new("Build", "local", choice, true, null, null, false, AutoJobContinue: true));
            await gate.WaitAsync(token);
            var origin = desk.Current(id)!.Turn;
            File.WriteAllText(Path.Combine(files.First, "release"), "");
            await WaitAsync(desk, () => desk.Current(id)?.Turn.JobEvents.Length == 1, token);
            gate.Release();
            await FinishedAsync(desk, id, token);
            var final = options.Home.Store.Recent(id).First();
            Expect(final.TurnId == origin.TurnId && final.JobEvents.Length == 1, "Background event started a second writer or was duplicated.");
            if (exhausted)
            {
                var completion = final.JobEvents.Single();
                Expect(fixture.Requests.Count == 2 && completion.DeliveredRequest is null, "Final request exceeded its budget.");
                Reject(() => options.Home.Store.Begin(final.Target, "Automatic", resume: id,
                    expectedLastTurn: final.TurnId, requestLimit: 2, automaticJob: completion.JobId));
            }
            else
            {
                Expect(fixture.Requests.Count == 3 && final.JobEvents is [{ DeliveredRequest: 3 }] &&
                    Guidance(fixture.Requests[2]).Contains(final.JobEvents[0].JobId.ToString(), StringComparison.Ordinal),
                    "The active writer did not consume its event on the next request.");
            }
        }
    }

    internal static async Task QuestionAndJobOrder(CancellationToken token)
    {
        foreach (var answerFirst in new[] { true, false })
        {
            using var files = new WorkspaceFixture();
            var options = await ConfigureLocalAsync(files, token);
            var choice = options.Providers.Choices().Single();
            var jobCall = Function("build", "start_job", """{"command":"while [ ! -f release ]; do sleep 0.1; done; printf done"}""");
            var ask = Function("question", "ask_user", Blocking);
            var fixture = new ResponseFixture(Start(0, "build", "start_job") + Finish(0, jobCall) +
                Start(1, "question", "ask_user") + Finish(1, ask) + Completed(jobCall, ask), Answer("Both events received."));
            await using var desk = Open(options, fixture, token);
            var id = await desk.StartAsync(new("Build", "local", choice, true, null, null, false, AutoJobContinue: true));
            await FinishedAsync(desk, id, token);
            var saved = options.Home.Store.Recent(id).First();
            Expect(saved.Result.Status == TurnStatus.WaitingForUser, "Expected waiting state.");
            var question = saved.Questions.Single();
            if (answerFirst)
                Expect(desk.ResolveQuestion(id, saved.TurnId, question.Id, "alpha"), "Could not answer first.");
            File.WriteAllText(Path.Combine(files.First, "release"), "");
            await WaitAsync(desk, () => options.Home.Store.Recent(id).First().JobEvents.Length == 1, token);
            if (!answerFirst)
                Expect(desk.ResolveQuestion(id, saved.TurnId, question.Id, "alpha"), "Could not answer second.");
            Expect(fixture.Requests.Count == 1 && desk.Current(id) is null, "A waiting conversation auto-executed.");
            await desk.StartAsync(new("Continue", "local", choice, true, id, saved.TurnId, false));
            await FinishedAsync(desk, id, token);
            var final = options.Home.Store.Recent(id).First();
            Expect(final.Questions is [{ Answer: "alpha", DeliveredRequest: 1 }] &&
                final.JobEvents is [{ DeliveredRequest: 1 }] && fixture.Requests.Count == 2, "Lost or duplicated concurrent events.");
        }
    }
}
