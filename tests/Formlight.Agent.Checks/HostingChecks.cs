using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;
using Formlight.Agent.Tools.Local;

namespace Formlight.Agent.Checks;

internal static class HostingChecks
{
    internal static async Task TurnOwnership(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var settings = files.Settings;
        var home = new AgentHome(settings);
        var providers = home.OpenProviders();
        providers.Save("example", "https://provider.invalid/api", "test", "dummy-fixture", false, true);
        var choice = providers.Choices().Single();
        Expect(providers.SelectProvider("missing", choice.Label) is null &&
            providers.SelectProvider(null, "removed") is null && providers.SelectProvider(null, null) == choice,
            "Missing providers must not silently switch to a default.");

        var catalog = await home.CreateCatalogAsync([new(new("local"), [new(new("main"), files.First)])],
            providers.ProtectedPaths(), token);
        await using var host = new LocalWorkspaceHost(catalog);
        await using var session = await host.OpenAsync("local", "main", cancellationToken: token);
        var model = new RecordingModel([new TextDelta("Done."), new ResponseCompleted()]);
        var provider = (model, new OutputRedactor("dummy-fixture"), 2);
        var request = new TurnRequest("Inspect", false, choice, null, null, null);
        try
        {
            using var rejected = await AgentRun.CreateAsync(home, providers, session, request, provider, token,
                (_, _) => throw new IOException("Injected job binding failure."));
            throw new InvalidOperationException("Expected a binding failure.");
        }
        catch (IOException error) when (error.Message == "Injected job binding failure.") { }

        var previous = home.Store.Latest().Single();
        Expect(previous.Result.Status == TurnStatus.Interrupted && model.Requests.Count == 0,
            "A failed binding ran the model or lost the recovery checkpoint.");
        var resume = request with { ConversationId = previous.ConversationId, ExpectedTurn = previous.TurnId };
        using (var run = await AgentRun.CreateAsync(home, providers, session, resume, provider, token))
        {
            var result = await run.RunAsync(token);
            Expect(result.Status == TurnStatus.Completed && run.Turn.Snapshot.Sequence == 2 &&
                model.Requests.Single().Tools.Select(tool => tool.Name)
                    .SequenceEqual([.. WorkspaceFixture.AskTools, .. WorkspaceFixture.HistoryTools]),
                "A resumed foreground turn lost its identity or received host-only tools.");
        }
        File.WriteAllText(Path.Combine(files.First, "probe"), "still open");
        Expect((await session.ReadFileAsync("probe", cancellationToken: token)).Data?.Content == "still open", "The turn closed a borrowed session.");

        // CLI callers have no Web publication callback. Admission must still restore their reservation.
        TurnRecord draft;
        using (var planning = home.Store.Begin(session.Target, "Plan", planning: true, requestLimit: 2))
        {
            planning.UpdatePlan(planning.Snapshot.TurnId, "Inspect", "Verify", [new("read", "Read source", PlanStepStatus.Pending)]);
            draft = planning.Snapshot;
        }
        var edit = new TurnRequest("Edit", true, choice, draft.ConversationId, draft.TurnId, null)
        {
            PlanApproval = draft.Plan!.Version
        };
        try
        {
            using var rejected = await AgentRun.CreateAsync(home, providers, session, edit, provider, token,
                (_, _) => throw new IOException("Rejected edit."));
            throw new InvalidOperationException("Expected edit binding to fail.");
        }
        catch (IOException error) when (error.Message == "Rejected edit.") { }
        var restored = home.Store.Recent(draft.ConversationId).First();
        var retry = edit with { ExpectedTurn = restored.TurnId, PlanApproval = restored.Plan!.Version };
        using (var aborted = await AgentRun.CreateAsync(home, providers, session, retry, provider, token))
        {
            aborted.AbortAdmission();
            var rejected = false;
            try { await aborted.RunAsync(token); }
            catch (InvalidOperationException) { rejected = true; }
            Expect(rejected && model.Requests.Count == 1 && aborted.Turn.Snapshot.Result.RequestNumber == 0,
                "An aborted admission started a model request.");
        }
        Expect(restored.PlanReservation == 0 && restored.Plan?.Status == PlanStatus.Draft &&
            restored.Plan.RemainingRequests == draft.Plan.RemainingRequests,
            "Admission without a publication callback consumed plan budget.");

        // History remains accessible while the provider registry needs repair.
        File.WriteAllText(settings, "invalid");
        using var http = new HttpClient(new ResponseFixture());
        using var output = new StringWriter();
        var exit = await new AskCommand(http).RunAsync(["history", "--settings", settings], output,
            TextWriter.Null, token);
        Expect(exit == 0 && output.ToString().Contains(previous.ConversationId.ToString(), StringComparison.Ordinal),
            "Reading history required a working model configuration.");
    }
}
