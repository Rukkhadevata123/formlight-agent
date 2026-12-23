using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;

namespace Formlight.Agent.Checks;

internal static class DeskChecks
{
    internal static async Task QueuedMessages(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var catalog = options.Providers;
        catalog.ConfigureModel(catalog.Choices().Single(), "other", "low,high", "low");
        var choice = catalog.Choices().Single(p => p.Model == "other");
        var gate = new ResponseGate();
        var fixture = new ResponseFixture(ResponseFixture.Answer("one"), ResponseFixture.Answer("two"))
        {
            BeforeResponse = gate.BeforeResponse
        };
        await using var desk = Open(options, fixture, token);
        var id = await desk.StartAsync(new("first", "local", choice, true, null, null, false, "high"));
        await gate.WaitAsync(token);
        var turn = desk.Current(id)!.Turn.TurnId;
        Expect(!desk.Queue(id, Guid.NewGuid(), "wrong") && desk.Queue(id, turn, "first note") &&
            desk.Queue(id, turn, "discard") && desk.Queue(id, turn, "第二条 🌅"), "Unexpected queue admission.");
        var discard = desk.Current(id)!.Turn.FollowUps[1].Id;
        var claims = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => desk.Withdraw(id, turn, discard))));
        Expect(claims.Count(t => t == "discard") == 1 && claims.Count(t => t is null) == 1, "Duplicate withdrawal.");
        var primary = catalog.Choices().Single(p => p.Primary);
        catalog.SetLimits(primary, primary.ProviderInput, primary.ProviderOutput, primary.Timeouts, 4, 12);
        gate.Release();
        await FinishedAsync(desk, id, token);
        Expect(fixture.Requests.Count == 2 && desk.Read(id, 3) is
            [{ Result.Diagnostics.Limit: var before }, { Result.Diagnostics.Limit: 12 }] && before == choice.RequestLimit(true),
            "Changing request limits cancelled a queued follow-up or modified the running budget.");
        var followUp = fixture.Requests[1].GetProperty("input").EnumerateArray()
            .Last(part => part.TryGetProperty("role", out var role) && role.ValueEquals("user"));
        Expect(followUp.GetProperty("content")[0].GetProperty("text").GetString() == "first note\n\n第二条 🌅",
            "Queued messages changed order or role in the provider request.");
        Expect(!desk.Queue(id, turn, "late") && !desk.Interrupt(id, turn, "late") &&
            desk.Read(id, 3) is [{ ReasoningEffort: "high" },
            {
                Prompt: "first note\n\n第二条 🌅", Editing: true,
                ReasoningEffort: "low", FromQueue: true, Result.Status: Core.TurnStatus.Completed
            }] &&
            fixture.Requests.Count == 2 && fixture.Requests[1].GetProperty("model").GetString() == "other" &&
            !fixture.Requests[1].GetRawText().Contains("discard", StringComparison.Ordinal),
            "Follow-up was lost, rerouted, repeated or inherited one-off effort.");

        var selected = catalog.Choices().Single(p => p.Model == "other");
        catalog.SetPreset(selected, "review", new(Requests: 8));
        var preset = catalog.Choices().Single(p => p.Preset == "review");
        catalog.SetPreset(preset, "review", new(Requests: 16));
        var updated = catalog.ForFollowUp(preset);
        Expect(updated.RequestLimit(true) == 16, "Queue ignored the updated preset budget.");
        catalog.SetPreset(updated, "review", new(Effort: "high", Requests: 24));
        Reject(() => catalog.ForFollowUp(updated));
    }

    internal static async Task PausedQueue(CancellationToken token)
    {
        foreach (var remove in new[] { false, true })
        {
            using var files = new WorkspaceFixture();
            var path = files.Settings;
            var options = await ConfigureLocalAsync(files, token);
            var gate = new ResponseGate();
            var fixture = new ResponseFixture(ResponseFixture.Answer("One"))
            {
                BeforeResponse = gate.BeforeResponse
            };
            Guid id;
            await using (var desk = Open(options, fixture, token))
            {
                var model = options.Providers.Choices().Single();
                id = await desk.StartAsync(new("wait", "local", model, false, null, null, false));
                await gate.WaitAsync(token);
                var turn = desk.Current(id)!.Turn.TurnId;
                Expect(desk.Queue(id, turn, "not sent"), "Queue admission failed.");
                if (remove)
                    options.Providers.Update(model, true);
                else
                    Expect(desk.Interrupt(id, turn, null) && !desk.Queue(id, turn, "late"), "Cancel race.");
                gate.Release();
                await FinishedAsync(desk, id, token);
                Expect(fixture.Requests.Count == 1 && (!remove || desk.Threads().Single().Error is not null),
                    "Auto-start after cancellation or silent provider fallback.");
            }
            var transport = new ResponseFixture();
            await using var restarted = Open(await Web.Hosting.WebOptions.LoadAsync(["--settings", path, "--root", files.First], token), transport, token);
            Expect(restarted.Current(id) is null && transport.Requests.Count == 0 &&
                restarted.Read(id, 2) is [{ FollowUps: [{ Text: "not sent" }] }], "Unsent messages lost or replayed after restart.");
        }
    }

    internal static async Task SubscriptionAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var pause = new ResponseGate(index: 1);
        var transport = new ResponseFixture(ResponseFixture.Answer("Done."), ResponseFixture.Answer("Done."))
        {
            BeforeResponse = pause.BeforeResponse
        };
        await using var desk = Open(options, transport, token);
        await using var slow = desk.Updates.WatchAsync(token).GetAsyncEnumerator(token);
        Expect(await slow.MoveNextAsync() && slow.Current == 0, "Missing initial subscription.");
        var model = options.Providers.Choices().Single();
        var id = await desk.StartAsync(new("first", "local", model, false, null, null, false));
        await FinishedAsync(desk, id, token);
        var original = desk.Read(id, 1).Single();
        Expect(original.Result.Status == Core.TurnStatus.Completed, $"First turn did not complete: {original.Result.Error}");

        var previous = desk.Threads().Single();
        var next = new Submission("second", "local", model, false, id, original.TurnId, false);
        await desk.StartAsync(next);
        await pause.WaitAsync(token);
        var current = desk.Current(id)!.Turn;
        Reject(() => desk.Delete(desk.Threads().Single()));
        var secondHost = new Core.ConversationStore(options.Conversations);
        Reject(() => secondHost.Delete(id, current.TurnId));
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
        Reject(() => desk.Delete(previous));
        Reject(() => secondHost.Delete(id, previous.LastTurn));
        var marker = Path.Combine(files.First, "intact");
        File.WriteAllText(marker, "original");
        var extra = Path.Combine(options.Conversations, id.ToString("N"), "unrelated.txt");
        File.WriteAllText(extra, "keep");
        Reject(() => desk.Delete(desk.Threads().Single()));
        Expect(File.ReadAllText(extra) == "keep", "Unrelated file removed.");
        File.Delete(extra);
        File.WriteAllText(Path.Combine(options.Conversations, id.ToString("N"), "writer.lock"), "");
        desk.Delete(desk.Threads().Single());
        Expect(!secondHost.Latest().Any() && desk.Threads().Length == 0 && File.ReadAllText(marker) == "original" &&
            !Directory.EnumerateFileSystemEntries(options.Conversations).Any(), "Conversation deletion changed unrelated data.");
        Console.WriteLine("PASS confirmed deletion only for inactive, current conversations");
        Console.WriteLine("PASS stale tab rejection, bounded updates and complete snapshots after reconnect");
    }
}
