using Formlight.Agent.Cli;
using Formlight.Agent.Web.Hosting;
using Formlight.Execution;
using static Formlight.Agent.Checks.DeskFixture;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class SelectionChecks
{
    internal static async Task ModelSelection()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.Home, "settings.json");
        var options = await ConfigureAsync(path, CancellationToken.None, "--root", files.First);
        var catalog = options.Providers;
        var primary = catalog.Choices().Single();
        catalog.ConfigureModel(primary, "other", "none, low, high", "low");
        var other = catalog.SelectProvider(primary.Id, null, "other")!;
        Expect(!other.Primary && !other.IsDefault && catalog.SelectProvider(null, null) == primary, "Ambiguous default.");
        var web = new ResponseFixture { Respond = _ => Answer("OK") };
        var cli = new ResponseFixture { Respond = _ => Answer("OK") };
        using var http = new HttpClient(cli);
        var command = new AskCommand(http);
        await using var desk = Open(options, web);
        foreach (var level in new string?[] { null, "high", "none", "omit" })
        {
            var expected = level switch { null => "low", "omit" => null, _ => level };
            var id = await desk.StartAsync(new("Ask", "local", other, false, null, null, false, level));
            await FinishedAsync(desk, id, CancellationToken.None);
            string[] flags = level is null ? [] : ["--effort", level];
            var code = await command.RunAsync(["ask", "--settings", path, "--root", files.First, "--provider", primary.Id,
                "--model", "other", .. flags, "Ask"], TextWriter.Null, TextWriter.Null, CancellationToken.None);
            Expect(code == 0 && desk.Read(id, 1).Single().ReasoningEffort == expected, "Wrong effort snapshot.");
            foreach (var request in new[] { web.Requests[^1], cli.Requests[^1] })
            {
                var actual = request.TryGetProperty("reasoning", out var reasoning) ? reasoning.GetProperty("effort").GetString() : null;
                Expect(request.GetProperty("model").GetString() == "other" && actual == expected, "Incorrect serialized model options.");
            }
        }
        await RejectAsync(() => desk.StartAsync(new("Ask", "local", other, false, null, null, false, "max")));
        var exit = await command.RunAsync(["ask", "--settings", path, "--root", files.First, "--model", "missing", "Ask"],
            TextWriter.Null, TextWriter.Null, CancellationToken.None);
        catalog.ConfigureModel(other, "other", "", null, remove: true);
        await RejectAsync(() => desk.StartAsync(new("Ask", "local", other, false, null, null, false)));
        Expect(exit != 0 && cli.Requests.Count == 4 && web.Requests.Count == 4 && desk.Threads().Length == 4,
            "An invalid or deleted choice fell back to another model.");
        var fresh = await WebOptions.LoadAsync(["--settings", path], default);
        await using var reopened = Open(fresh, new ResponseFixture());
        var project = await reopened.RegisterAsync(await fresh.Workspaces.InspectAsync(files.First, default), default);
        Expect(project.Id == "local" && reopened.Threads().Length == 8, "Reopening a startup root lost CLI or Web history.");
    }

    internal static async Task WorkspaceSelection()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(CancellationToken.None);
        var path = Path.Combine(files.Home, "settings.json");
        var options = await ConfigureAsync(path, CancellationToken.None);
        var list = options.Workspaces;
        var model = options.Providers.Choices().Single();
        var reference = await files.CatalogAsync(CancellationToken.None);
        using var writer = reference.ReserveForMaintenance(new("alpha", "main"));
        var fixture = new ResponseFixture(Answer("Ok"), Answer("Ready"));
        Guid id;
        string firstId;
        await using (var desk = Open(options, fixture))
        {
            Expect(list.Items.Count == 0, "Unrequested workspace.");
            var first = await desk.RegisterAsync(await list.InspectAsync(files.First, default), default);
            firstId = first.Id;
            var second = await desk.RegisterAsync(await list.InspectAsync(files.Second, default), default);
            Expect(first.Head == "refs/heads/sample" && !first.Slot!.InUse, "Registration reserved a writer or missed the branch.");
            await RejectAsync(() => list.InspectAsync(files.Home, default));
            var nested = await list.InspectAsync(Path.Combine(files.First, "sub"), default);
            await RejectAsync(() => desk.RegisterAsync(nested, default));
            try
            {
                await desk.StartAsync(new("No", first.Id, model, false, null, null, false));
                throw new InvalidOperationException("Started a turn on another host's directory.");
            }
            catch (WorkspaceBusyException) { }
            id = await desk.StartAsync(new("Allowed", second.Id, model, false, null, null, false));
            await FinishedAsync(desk, id, default);
            using var available = reference.ReserveForMaintenance(new("beta", "main"));
            await desk.ForgetAsync(second.Id, default);
            Expect(desk.Read(id, 1).Length == 1 && !list.Find(second.Id)!.Recent, "Removing a bookmark deleted history.");
            writer.Dispose();
            var retry = await desk.StartAsync(new("Retry", first.Id, model, false, null, null, false));
            await FinishedAsync(desk, retry, default);
            Expect(fixture.Requests.Count == 2 && !first.Slot!.InUse, "Busy selection reached the model or retained the writer.");
        }
        Directory.Move(files.First, Path.Combine(files.Home, "original"));
        Directory.CreateDirectory(files.First);
        var reloaded = await WebOptions.LoadAsync(["--settings", path], default);
        await using var restarted = Open(reloaded, new ResponseFixture());
        Expect(reloaded.Workspaces.Find(firstId) is { Recent: true, Slot: null } &&
            restarted.Read(id, 1).Length == 1 && restarted.Threads().Length == 2, "Lost history or adopted a replacement root.");
        await RejectAsync(() => restarted.StartAsync(new("Do not write", firstId, model, false, null, null, false)));
        await restarted.ForgetAsync(firstId, default);
        var replacement = await restarted.RegisterAsync(await reloaded.Workspaces.InspectAsync(files.First, default), default);
        Expect(firstId != replacement.Id && reloaded.Workspaces.Find(firstId)!.Slot is null &&
            restarted.Threads().Any(t => t.Project == firstId), "Replaced directory inherited old history.");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try
        {
            await action();
            throw new InvalidOperationException("Expected rejection.");
        }
        catch (Exception e) when (e is InvalidDataException or WorkspaceException) { }
    }
}
