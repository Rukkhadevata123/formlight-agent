using System.Net;
using System.Text;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.DeskFixture;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

internal static class DeskChecks
{
    internal static async Task QueuedMessages()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var options = await ConfigureAsync(Path.Combine(files.Home, "settings.json"), default, "--root", files.First);
        var catalog = options.Providers;
        catalog.ConfigureModel(catalog.Choices().Single(), "other", "low,high", "low");
        var choice = catalog.Choices().Single(p => p.Model == "other");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new ResponseFixture(ResponseFixture.Answer("one"), ResponseFixture.Answer("two"))
        {
            BeforeResponse = (i, token) =>
            {
                if (i > 0)
                    return Task.CompletedTask;
                ready.SetResult();
                return release.Task.WaitAsync(token);
            }
        };
        await using var desk = Open(options, fixture);
        var id = await desk.StartAsync(new("first", "local", choice, true, null, null, false, "high"));
        await ready.Task;
        var turn = desk.Current(id)!.Turn.TurnId;
        Expect(!desk.Queue(id, Guid.NewGuid(), "wrong") && desk.Queue(id, turn, "first note") &&
            desk.Queue(id, turn, "discard") && desk.Queue(id, turn, "第二条 🌅"), "Unexpected queue admission.");
        var discard = desk.Current(id)!.Turn.FollowUps[1].Id;
        var claims = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => desk.Withdraw(id, turn, discard))));
        Expect(claims.Count(t => t == "discard") == 1 && claims.Count(t => t is null) == 1, "Duplicate withdrawal.");
        release.SetResult();
        await FinishedAsync(desk, id, default);
        Expect(!desk.Queue(id, turn, "late") && !desk.Interrupt(id, turn, "late") &&
            desk.Read(id, 3) is [{ ReasoningEffort: "high" },
            {
                Prompt: "first note\n\n第二条 🌅", Editing: true,
                ReasoningEffort: "low", FromQueue: true, Result.Status: Core.TurnStatus.Completed
            }] &&
            fixture.Requests.Count == 2 && fixture.Requests[1].GetProperty("model").GetString() == "other" &&
            !fixture.Requests[1].GetRawText().Contains("discard", StringComparison.Ordinal),
            "Follow-up was lost, rerouted, repeated or inherited one-off effort.");
    }

    internal static async Task PausedQueue()
    {
        foreach (var remove in new[] { false, true })
        {
            using var files = new WorkspaceFixture();
            Directory.CreateDirectory(files.First);
            var path = Path.Combine(files.Home, "settings.json");
            var options = await ConfigureAsync(path, default, "--root", files.First);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fixture = new ResponseFixture(ResponseFixture.Answer("One"))
            {
                BeforeResponse = (_, token) =>
                {
                    ready.SetResult();
                    return release.Task.WaitAsync(token);
                }
            };
            Guid id;
            await using (var desk = Open(options, fixture))
            {
                var model = options.Providers.Choices().Single();
                id = await desk.StartAsync(new("wait", "local", model, false, null, null, false));
                await ready.Task;
                var turn = desk.Current(id)!.Turn.TurnId;
                Expect(desk.Queue(id, turn, "not sent"), "Queue admission failed.");
                if (remove)
                    options.Providers.Update(model, true);
                else
                    Expect(desk.Interrupt(id, turn, null) && !desk.Queue(id, turn, "late"), "Cancel race.");
                release.SetResult();
                await FinishedAsync(desk, id, default);
                Expect(fixture.Requests.Count == 1 && (!remove || desk.Threads().Single().Error is not null),
                    "Auto-start after cancellation or silent provider fallback.");
            }
            var transport = new ResponseFixture();
            await using var restarted = Open(await Web.Hosting.WebOptions.LoadAsync(["--settings", path, "--root", files.First], default), transport);
            Expect(restarted.Current(id) is null && transport.Requests.Count == 0 &&
                restarted.Read(id, 2) is [{ FollowUps: [{ Text: "not sent" }] }], "Unsent messages lost or replayed after restart.");
        }
    }

    internal static async Task SubscriptionAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var options = await WebOptions.LoadAsync(
            ["--settings", Path.Combine(files.Home, "settings.json"), "--root", files.First], token);
        options.Providers.Save("fixture", "https://provider.invalid/api", "test", "fixture-key", false, true);
        var pause = new PausingTransport();
        await using var desk = Open(options, pause);
        await using var slow = desk.Updates.WatchAsync(token).GetAsyncEnumerator(token);
        Expect(await slow.MoveNextAsync() && slow.Current == 0, "Missing initial subscription.");
        var model = options.Providers.Choices().Single();
        var id = await desk.StartAsync(new("first", "local", model, false, null, null, false));
        await FinishedAsync(desk, id, token);
        var original = desk.Read(id, 1).Single();
        Expect(original.Result.Status == Core.TurnStatus.Completed, "First turn did not complete.");

        var previous = desk.Threads().Single();
        var next = new Submission("second", "local", model, false, id, original.TurnId, false);
        await desk.StartAsync(next);
        await pause.Entered.Task.WaitAsync(token);
        var current = desk.Current(id)!.Turn;
        RejectDelete(() => desk.Delete(desk.Threads().Single()));
        var secondHost = new Core.ConversationStore(options.Conversations);
        RejectDelete(() => secondHost.Delete(id, current.TurnId));
        Expect(!desk.Interrupt(id, original.TurnId, null) && !desk.Interrupt(id, original.TurnId, "stale") &&
            desk.Current(id) is { Cancelling: false, Turn.Instructions.IsEmpty: true }, "Old tab affected the new turn.");
        Expect(desk.Interrupt(id, current.TurnId, null), "Active cancel failed.");
        await FinishedAsync(desk, id, token);
        try
        {
            await desk.StartAsync(next);
            throw new InvalidOperationException("Accepted a stale follow-up.");
        }
        catch (InvalidDataException) { }
        await using var fresh = desk.Updates.WatchAsync(token).GetAsyncEnumerator(token);
        Expect(await fresh.MoveNextAsync() && await slow.MoveNextAsync() && slow.Current == fresh.Current &&
            desk.Read(id, 2) is [{ Result.Status: Core.TurnStatus.Completed }, { Result.Status: Core.TurnStatus.Cancelled }],
            "Slow or reconnected subscriber failed to catch up.");
        RejectDelete(() => desk.Delete(previous));
        RejectDelete(() => secondHost.Delete(id, previous.LastTurn));
        var marker = Path.Combine(files.First, "intact");
        File.WriteAllText(marker, "original");
        var extra = Path.Combine(options.Conversations, id.ToString("N"), "unrelated.txt");
        File.WriteAllText(extra, "keep");
        RejectDelete(() => desk.Delete(desk.Threads().Single()));
        Expect(File.ReadAllText(extra) == "keep", "Unrelated file removed.");
        File.Delete(extra);
        File.WriteAllText(Path.Combine(options.Conversations, id.ToString("N"), "writer.lock"), "");
        desk.Delete(desk.Threads().Single());
        Expect(!secondHost.Latest().Any() && desk.Threads().Length == 0 && File.ReadAllText(marker) == "original" &&
            !Directory.EnumerateFileSystemEntries(options.Conversations).Any(), "Conversation deletion changed unrelated data.");
        Console.WriteLine("PASS confirmed deletion only for inactive, current conversations");
        Console.WriteLine("PASS stale tab rejection, bounded updates and complete snapshots after reconnect");
    }

    private sealed class PausingTransport : HttpMessageHandler
    {
        private int _requests;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (++_requests == 2)
            {
                Entered.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ResponseFixture.Answer("Done."), Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
