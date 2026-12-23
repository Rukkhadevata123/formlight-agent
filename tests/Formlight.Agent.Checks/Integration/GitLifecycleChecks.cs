using Formlight.Agent.Core;
using Formlight.Agent.Web.Hosting;
using Formlight.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks.Integration;

internal sealed partial class GitChecks
{
    // Pause a particular status read without stalling Git or the test runner's synchronization context.
    private sealed class StatusGate(string root)
    {
        private ResponseGate? _next;

        internal ResponseGate PauseNext()
        {
            var gate = new ResponseGate();
            Interlocked.Exchange(ref _next, gate);
            return gate;
        }

        internal async Task<string> ReadAsync(string directory, CancellationToken token, params string[] arguments)
        {
            if (directory == root && arguments.Contains("status") && Interlocked.Exchange(ref _next, null) is { } gate)
                await gate.BeforeResponse(0, token);
            return await GitWorktree.ReportAsync(directory, token, arguments);
        }
    }

    private AgentDesk OpenDesk(WebOptions options, ResponseFixture service, StatusGate gate)
    {
        return new AgentDesk(options, service, new Lifetime(token), NullLogger<AgentDesk>.Instance, gitReport: gate.ReadAsync);
    }

    internal async Task ConcurrentReviewAdmission()
    {
        using var files = new WorkspaceFixture();
        await InitAsync(files.First);
        Directory.CreateDirectory(files.Second);
        var options = await ConfigureAsync(files.Settings, token, "--root", files.First, "--workspace", "other", files.Second);
        var choice = options.Providers.Choices().Single();
        var service = new ResponseFixture(Answer("Ready"), Answer("Other"), Answer("""{"findings":[],"limitations":"Static"}"""));
        var gate = new StatusGate(files.First);
        await using var desk = OpenDesk(options, service, gate);
        var id = await desk.StartAsync(new("first", "local", choice, false, null, null, false));
        await FinishedAsync(desk, id, token);
        var previous = desk.Threads().Single();
        var request = new Submission("check", "local", choice, false, id, previous.LastTurn, false, Inputs: new() { Review = new() });
        try
        {
            await desk.StartAsync(request);
            throw new InvalidOperationException("An empty review should release its reservation without starting a turn.");
        }
        catch (InvalidDataException) { }
        File.AppendAllText(Path.Combine(files.First, "Bounds.cs"), "// review\n");
        var pause = gate.PauseNext();
        var review = desk.StartAsync(request);
        try
        {
            await pause.WaitAsync(token);
            var other = await desk.StartAsync(new("other", "other", choice, false, null, null, false));
            await FinishedAsync(desk, other, token);
            await desk.ForgetAsync("other", token);
            Expect(desk.Read(other, 1).Single().Answer == "Other" && !review.IsCompleted, "Unrelated workspace waited for review.");
            try
            {
                await desk.StartAsync(request);
                throw new InvalidOperationException("Duplicate submission admitted.");
            }
            catch (InvalidDataException) { }
        }
        finally { pause.Release(); }
        Expect(await review == id, "Review changed conversation.");
        await FinishedAsync(desk, id, token);
        Expect(service.Requests.Count == 3 && desk.Read(id, 2) is [_, { Review: not null, Result.Status: TurnStatus.Completed }] &&
            options.Workspaces.Items.All(w => !w.Slot!.InUse), "Duplicate review or leaked lease.");
    }

    internal async Task ShutdownDuringAdmission()
    {
        using var files = new WorkspaceFixture();
        await InitAsync(files.First);
        var options = await ConfigureLocalAsync(files, token);
        var gate = new StatusGate(files.First);
        var service = new ResponseFixture();
        var desk = OpenDesk(options, service, gate);
        var pause = gate.PauseNext();
        var start = desk.StartAsync(new("check", "local", options.Providers.Choices().Single(), false, null, null, false,
            Inputs: new() { Review = new() }));
        try { await pause.WaitAsync(token); }
        finally { await desk.DisposeAsync(); }
        Expect(!options.Workspaces.Items.Single().Slot!.InUse &&
            !options.Home.Store.Latest().Any() && service.Requests.Count == 0, "Host shutdown did not drain pending Git preparation.");
        try
        {
            await start;
            throw new InvalidOperationException("Review admitted during host shutdown.");
        }
        catch (OperationCanceledException) { }
    }

    internal async Task CancelDuringGitInspection()
    {
        using var files = new WorkspaceFixture();
        await InitAsync(files.First);
        var options = await ConfigureLocalAsync(files, token);
        var gate = new StatusGate(files.First);
        var model = new ResponseGate();
        var service = new ResponseFixture(Answer("Final"), Answer("Next")) { BeforeResponse = model.BeforeResponse };
        await using var desk = OpenDesk(options, service, gate);
        var id = await desk.StartAsync(new("ask", "local", options.Providers.Choices().Single(), false, null, null, false));
        await model.WaitAsync(token);
        var turn = desk.Current(id)!.Turn.TurnId;
        Expect(desk.Queue(id, turn, "follow-up"), "Queue rejected during response.");
        var pause = gate.PauseNext();
        model.Release();
        try
        {
            await pause.WaitAsync(token);
            Expect(!desk.Interrupt(id, turn, null), "Cancellation accepted during terminal Git inspection.");
            Expect(desk.Current(id) is { Stage: "正在核对 Git 变更", BudgetHint: null, CanSteer: false } &&
                !desk.Queue(id, turn, "too late") && !desk.Interrupt(id, turn, "late change") &&
                !desk.FinishEarly(id, turn), "Terminal inspection reopened the completed turn.");
        }
        finally { pause.Release(); }
        await FinishedAsync(desk, id, token);
        Expect(service.Requests.Count == 2 && desk.Read(id, 2) is
            [{ Answer: "Final", Result.StopReason: null, FollowUps: [{ Text: "follow-up" }] }, { Answer: "Next", FromQueue: true }],
            "Late stop dropped a queued successor or changed the completed answer.");
    }
}
