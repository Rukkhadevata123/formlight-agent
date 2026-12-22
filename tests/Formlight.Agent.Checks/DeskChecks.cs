using System.Net;
using System.Text;
using Formlight.Agent.Web.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

internal static class DeskChecks
{
    internal static async Task SubscriptionAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var options = await WebOptions.LoadAsync(
            ["--settings", Path.Combine(files.Home, "settings.json"), "--root", files.First], token);
        options.Providers.Save("fixture", "https://provider.invalid/api", "test", "fixture-key", false, true);
        var pause = new PausingTransport();
        await using var desk = new AgentDesk(options, pause, new Lifetime(), NullLogger<AgentDesk>.Instance);
        await using var slow = desk.Updates.WatchAsync(token).GetAsyncEnumerator(token);
        Expect(await slow.MoveNextAsync() && slow.Current == 0, "Missing initial subscription.");
        var model = options.Providers.Choices().Single().Label;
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

    internal static void RejectDelete(Action delete)
    {
        try
        {
            delete();
            throw new InvalidOperationException("Unexpected deletion.");
        }
        catch (InvalidDataException) { }
    }

    internal static async Task FinishedAsync(AgentDesk desk, Guid id, CancellationToken token)
    {
        await foreach (var _ in desk.Updates.WatchAsync(token))
        {
            if (desk.Current(id) is null)
                return;
        }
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

    internal sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;

        public void StopApplication() { }
    }
}
