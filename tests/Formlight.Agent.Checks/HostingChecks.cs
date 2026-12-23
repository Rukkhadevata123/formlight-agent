using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;
using Formlight.Agent.Tools.Local;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

internal static class HostingChecks
{
    internal static async Task TurnOwnership()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var settings = Path.Combine(files.Home, "settings.json");
        var home = new AgentHome(settings);
        var providers = home.OpenProviders();
        providers.Save("example", "https://provider.invalid/api", "test", "dummy-fixture", false, true);
        var choice = providers.Choices().Single();
        Expect(providers.SelectProvider("missing", choice.Label) is null &&
            providers.SelectProvider(null, "removed") is null && providers.SelectProvider(null, null) == choice,
            "Missing providers must not silently switch to a default.");

        var catalog = await home.CreateCatalogAsync([new(new("local"), [new(new("main"), files.First)])],
            providers.ProtectedPaths(), CancellationToken.None);
        await using var host = new LocalWorkspaceHost(catalog);
        await using var session = await host.OpenAsync("local", "main");
        var model = new RecordingModel([new TextDelta("Done."), new ResponseCompleted()]);
        var provider = (model, new OutputRedactor("dummy-fixture"), 2);
        var request = new TurnRequest("Inspect", false, choice, null, null, null);
        try
        {
            using var rejected = await AgentRun.CreateAsync(home, providers, session, request, provider, default,
                (_, _) => throw new IOException("Injected job binding failure."));
            throw new InvalidOperationException("Expected a binding failure.");
        }
        catch (IOException error) when (error.Message == "Injected job binding failure.") { }

        var previous = home.Store.Latest().Single();
        Expect(previous.Result.Status == TurnStatus.Interrupted && model.Requests.Count == 0,
            "A failed binding ran the model or lost the recovery checkpoint.");
        var resume = request with { ConversationId = previous.ConversationId, ExpectedTurn = previous.TurnId };
        using (var run = await AgentRun.CreateAsync(home, providers, session, resume, provider, default))
        {
            var result = await run.RunAsync(CancellationToken.None);
            Expect(result.Status == TurnStatus.Completed && run.Turn.Snapshot.Sequence == 2 &&
                model.Requests.Single().Tools.Select(tool => tool.Name).SequenceEqual(["read_file", "bash", "read_output"]),
                "A resumed foreground turn lost its identity or received host-only tools.");
        }
        File.WriteAllText(Path.Combine(files.First, "probe"), "still open");
        Expect((await session.ReadFileAsync("probe")).Data?.Content == "still open", "The turn closed a borrowed session.");

        // History remains accessible while the provider registry needs repair.
        File.WriteAllText(settings, "invalid");
        using var http = new HttpClient(new ResponseFixture());
        using var output = new StringWriter();
        var exit = await new AskCommand(http).RunAsync(["history", "--settings", settings], output,
            TextWriter.Null, CancellationToken.None);
        Expect(exit == 0 && output.ToString().Contains(previous.ConversationId.ToString(), StringComparison.Ordinal),
            "Reading history required a working model configuration.");
    }
}
