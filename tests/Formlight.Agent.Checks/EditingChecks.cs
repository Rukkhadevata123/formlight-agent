using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class EditingChecks
{
    private const string Build = "dotnet build Sample.csproj --nologo --disable-build-servers -p:NuGetAudit=false -p:RestoreSources=. -o build";
    private const string Patch = "*** Begin Patch\n*** Add File: Sample.cs\n+public class Sample {}\n*** End Patch";

    private static string Edit(bool preview, string patch = Patch)
    {
        return JsonSerializer.Serialize(new { patch, dry_run = preview });
    }

    private static ModelEvent[] Operation(string tool, string arguments)
    {
        return [.. Call("same-id", arguments, tool), new ResponseCompleted()];
    }

    internal static async Task InterleaveAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        foreach (var root in new[] { files.First, files.Second })
        {
            File.WriteAllText(Path.Combine(root, "Sample.csproj"),
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        }

        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        Guid firstId;
        Guid firstTurn;
        await using (var host = new LocalWorkspaceHost(await files.CatalogAsync(token)))
        {
            await using var first = await host.OpenAsync("alpha", "main", cancellationToken: token);
            await using var second = await host.OpenAsync("beta", "main", cancellationToken: token);
            await CheckPreviewAsync(second, files.Second, token);
            using var a = store.Begin(first.Target, "Build alpha and wait.", editing: true);
            using var b = store.Begin(second.Target, "Build beta and test.", editing: true);
            firstId = a.Snapshot.ConversationId;
            firstTurn = a.Snapshot.TurnId;
            var preview = Operation("apply_patch", Edit(true));
            var commit = Operation("apply_patch", Edit(false));
            var build = Operation("bash", JsonSerializer.Serialize(new { command = Build, timeout_seconds = 60 }));
            var wait = Operation("bash", """{"command":": > active; sleep 60; : > late","timeout_seconds":90}""");
            var modelA = new RecordingModel(preview, commit, build, wait);
            var running = new AgentLoop(modelA, WorkspaceTools.Create(first, true)).RunAsync(a, token);
            await WorkspaceChecks.WaitForStartAsync(files.First, "active", running, token);
            ConversationChecks.Reject(() => store.Begin(first.Target, "overlap", resume: firstId));
            Expect(!a.Cancel(b.Snapshot.TurnId) && !a.Steer(b.Snapshot.TurnId, "wrong"),
                "Cross-conversation input changed an active turn.");
            var modelB = new RecordingModel(preview, commit, build, Operation("bash", """{"command":"exit 7"}"""),
                [new TextDelta("Test failed."), new ResponseCompleted()]);
            var result = await new AgentLoop(modelB, WorkspaceTools.Create(second, true)).RunAsync(b, token);
            Expect(result.Status == TurnStatus.Completed && !running.IsCompleted &&
                Data(result, 3).GetProperty("exitCode").GetInt32() == 7, "Parallel test lost its exit status.");
            Expect(a.Cancel(firstTurn), "Could not cancel task A.");
            var cancelled = await running;
            Expect(cancelled.Status == TurnStatus.Cancelled && !File.Exists(Path.Combine(files.First, "late")) &&
                cancelled.Steps[3].Exchanges.Single().Result.Status == ToolStatus.Cancelled,
                "Did not drain the running command.");
        }

        var history = store.Latest().ToArray();
        Expect(history.Length == 2, "Missing independent conversations.");
        HashSet<Guid> changes = [];
        foreach (var record in history)
        {
            var root = record.ConversationId == firstId ? files.First : files.Second;
            var preview = Data(record.Result, 0);
            var applied = Data(record.Result, 1);
            var receipt = applied.GetProperty("commit");
            var build = Data(record.Result, 2);
            Expect(preview.GetProperty("dryRun").GetBoolean() &&
                preview.GetProperty("diff").GetString() == applied.GetProperty("diff").GetString() &&
                receipt.GetProperty("state").GetString() == "Committed" &&
                changes.Add(receipt.GetProperty("changeId").GetGuid()) && receipt.GetProperty("runId").GetGuid() != Guid.Empty,
                "Lost preview or change identity.");
            Expect(build.GetProperty("exitCode").GetInt32() == 0 && File.Exists(Path.Combine(root, "build", "Sample.dll")),
                $"Sample build failed: {build}");
        }

        await using var restarted = new LocalWorkspaceHost(await files.CatalogAsync(token));
        await using var rebound = await restarted.OpenAsync("alpha", "main", cancellationToken: token);
        using var next = store.Begin(rebound.Target, "Inspect the cancelled build.", resume: firstId);
        Expect(!next.Cancel(firstTurn) && !next.Steer(firstTurn, "stale"), "Old input redirected to a new turn.");
        var followup = new RecordingModel(Operation("read_file", """{"path":"Sample.cs"}"""),
            [new TextDelta("Found."), new ResponseCompleted()]);
        var done = await new AgentLoop(followup, WorkspaceTools.Create(rebound)).RunAsync(next, token);
        var context = followup.Requests[0].PriorContext;
        Expect(done.Status == TurnStatus.Completed && context.Contains("Build alpha", StringComparison.Ordinal) &&
            !context.Contains("Build beta", StringComparison.Ordinal) && context.Contains("Cancelled", StringComparison.Ordinal) &&
            followup.Requests[0].History.IsEmpty && store.Recent(firstId).Count() == 2,
            "Restart inherited a handle, stale request or the wrong conversation.");
        Console.WriteLine("PASS two conversations edit and build .NET projects, cancellation, history and fresh binding");
    }

    private static async Task CheckPreviewAsync(IWorkspaceSession session, string root, CancellationToken token)
    {
        const string changed = "*** Begin Patch\n*** Add File: Other.cs\n+unexpected\n*** End Patch";
        var model = new RecordingModel(Operation("apply_patch", Edit(false)),
            [.. Call("preview", Edit(true), "apply_patch"), .. Call("tooEarly", Edit(false), "apply_patch"), new ResponseCompleted()],
            Operation("apply_patch", Edit(false, changed)), [new TextDelta("Skipped."), new ResponseCompleted()]);
        var result = await new AgentLoop(model, WorkspaceTools.Create(session, true)).RunAsync("Check preview.", token);
        Expect(result.Steps.SelectMany(s => s.Exchanges).Select(e => e.Result.Status).SequenceEqual(
            [ToolStatus.Failed, ToolStatus.Completed, ToolStatus.Failed, ToolStatus.Failed]) &&
            !File.Exists(Path.Combine(root, "Sample.cs")) && !File.Exists(Path.Combine(root, "Other.cs")),
            "Accepted a missing, same-batch or mismatched preview.");
    }

    private static JsonElement Data(TurnResult result, int index)
    {
        return JsonElement.Parse(result.Steps[index].Exchanges.Single().Result.Content).GetProperty("data");
    }

    internal static async Task CliAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        var settings = Path.Combine(files.Home, "model.json");
        var key = Path.Combine(files.Home, "credential");
        File.WriteAllText(key, "dummy-fixture");
        File.WriteAllText(settings, ProfileJson(new
        {
            protocol = "responses",
            endpoint = "https://provider.invalid/api",
            model = "test-choice",
            apiKeyFile = key,
            maxRequests = 4
        }));
        string[] select = ["--root", files.First, "--settings", settings];
        // Probe with a temporary credential only. Bash can read same-account files outside the checkout.
        var command = """{"command":"test -z \"$FORMLIGHT_TEST_KEY\" && cat ../credential; cat large.txt; echo tail-marker; exit 7"}""";
        var fixture = new ResponseFixture(ToolStream("preview", "apply_patch", Edit(true)),
            ToolStream("commit", "apply_patch", Edit(false)), ToolStream("check", "bash", command),
            Answer("Updated Sample.cs. Test failed."), Answer("Second turn."));
        using var http = new HttpClient(fixture);
        var cli = new AskCommand(http);
        using var output = new StringWriter();
        using var error = new StringWriter();
        Task<int> Run(string[] args)
        {
            return cli.RunAsync(args, output, error, token);
        }
        var original = Environment.GetEnvironmentVariable("FORMLIGHT_TEST_KEY");
        try
        {
            Environment.SetEnvironmentVariable("FORMLIGHT_TEST_KEY", "dummy-fixture");
            Expect(await Run(["edit", .. select, "Add a class."]) == 0, $"Edit failed: {error}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORMLIGHT_TEST_KEY", original);
        }
        var trace = error.ToString();
        var summary = fixture.Requests[3].GetProperty("input").GetRawText();
        Expect(fixture.Requests[0].GetProperty("tools").GetArrayLength() == 3 &&
            trace.Contains("change=", StringComparison.Ordinal) && trace.Contains("exit=7", StringComparison.Ordinal) &&
            summary.Contains("contextTruncated", StringComparison.Ordinal) && summary.Contains("[redacted]", StringComparison.Ordinal) &&
            summary.Contains("exitCode", StringComparison.Ordinal) && summary.Length < 10000,
            $"Edit receipts, bounded evidence or secret filtering missing: {trace}");

        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        var recorded = store.Latest().Single();
        var changes = recorded.Result.Steps.Take(2).Select(step =>
            JsonElement.Parse(step.Exchanges.Single().Result.Content).GetProperty("data")).ToArray();
        var sent = JsonElement.Parse(fixture.Requests[2].GetProperty("input").EnumerateArray().Last().GetProperty("output").GetString()!);
        Expect(changes[0].GetProperty("diff").GetString() == changes[1].GetProperty("diff").GetString() &&
            !sent.GetProperty("data").TryGetProperty("diff", out _) &&
            sent.GetProperty("data").GetProperty("commit").GetProperty("state").GetString() == "Committed" &&
            sent.GetProperty("data").GetProperty("statistics").GetProperty("addedLines").GetInt32() == 1 &&
            summary.Contains("diffMatchesPreview", StringComparison.Ordinal),
            "A verified duplicate diff was sent twice or local history lost the original.");
        var id = store.Latest().Single().ConversationId.ToString("N");
        output.GetStringBuilder().Clear();
        File.Delete(key);
        Expect(await Run(["history", "--settings", settings, id]) == 0 && await Run(["history", "--settings", settings]) == 0 &&
            output.ToString().Contains(new string('z', 12000), StringComparison.Ordinal) &&
            !output.ToString().Contains("dummy-fixture", StringComparison.Ordinal) &&
            !trace.Contains("dummy-fixture", StringComparison.Ordinal), "History lost data or exposed a credential.");
        Expect(await Run(["ask", .. select, "--resume", id, "Question"]) == 1 && fixture.Requests.Count == 4,
            "Missing credential resulted in a new request.");
        fixture.Credential = "rotated-fixture";
        File.WriteAllText(key, fixture.Credential);
        Expect(await Run(["ask", "--settings", settings, "--root", files.Second, "--resume", id, "Wrong workspace"]) == 1 &&
            fixture.Requests.Count == 4 && error.ToString().Contains("directory changed", StringComparison.Ordinal),
            "Wrong checkout was accepted.");
        Expect(await Run(["ask", .. select, "--resume", id, "What happened?"]) == 0, $"Resume failed: {error}");
        var request = fixture.Requests[4];
        Expect(request.GetProperty("tools").GetArrayLength() == 2 &&
            request.GetProperty("input")[0].GetRawText().Contains("Updated Sample.cs", StringComparison.Ordinal) &&
            request.GetProperty("input").GetArrayLength() == 2, "Cross-turn context lost or edit mode persisted.");
        await Execution.GitWorktree.QueryAsync(files.First, token, "symbolic-ref", "HEAD", "refs/heads/other");
        Expect(await Run(["edit", .. select, "--resume", id, "Changed branch"]) == 1 && fixture.Requests.Count == 5 &&
            error.ToString().Contains("Git branch", StringComparison.Ordinal), "Changed branch reached the model.");
        Console.WriteLine("PASS edit and ask via Responses, credential handling, context limits and offline history");
    }
}
