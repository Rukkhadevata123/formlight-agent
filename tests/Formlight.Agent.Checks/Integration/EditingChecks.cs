using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks.Integration;

internal static class EditingChecks
{
    private const string Build = "dotnet build Sample.csproj --nologo --disable-build-servers -p:NuGetAudit=false -p:RestoreSources=. -o build";
    private const string Patch = "*** Begin Patch\n*** Add File: Sample.cs\n+public class Sample {}\n*** End Patch";

    private static string Preview => JsonSerializer.Serialize(new { patch = Patch });

    private static void CreateProject(string root)
    {
        File.WriteAllText(Path.Combine(root, "Sample.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
    }

    internal static async Task LargePatchBuildAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        CreateProject(files.First);
        var source = "namespace Original;\n" + string.Concat(Enumerable.Repeat("// context\n", 16)) + "public class Old {}\n";
        File.WriteAllText(Path.Combine(files.First, "Sample.cs"), source);
        var patch = $$"""
            *** Begin Patch
            *** Add File: A.txt
            +{{string.Concat(Enumerable.Repeat("a100", 950))}}
            *** Update File: Sample.cs
            @@
            -namespace Original;
            +namespace Current;
            @@
            -public class Old {}
            +public class ImportantMiddleChange {}
            *** Add File: Z.txt
            +{{new string('z', 4400)}}
            *** End Patch
            """.ReplaceLineEndings("\n");
        var index = 0;
        var preview = Guid.Empty;
        var first = 0;
        var last = 0;
        var service = new ResponseFixture
        {
            Respond = request =>
            {
                var input = request.GetProperty("input");
                switch (++index)
                {
                    case 1:
                        return ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch }));
                    case 2:
                        var reply = JsonElement.Parse(LastOutput(input));
                        preview = reply.GetProperty("outputId").GetGuid();
                        var gap = reply.GetProperty("omitted")[0];
                        first = gap.GetProperty("start").GetInt32();
                        last = gap.GetProperty("end").GetInt32();
                        Expect(!input.GetRawText().Contains("ImportantMiddleChange", StringComparison.Ordinal)
                            && input.GetRawText().Contains("patchOmitted", StringComparison.Ordinal)
                            && reply.GetProperty("callId").GetGuid() == preview, "Preview or call identity was lost.");
                        return ToolStream("hunk", "read_output",
                            JsonSerializer.Serialize(new { output_id = preview, field = "diff", file = "Sample.cs", hunk = 2 }));
                    case 3:
                        var body = JsonElement.Parse(LastOutput(input)).GetProperty("data").GetProperty("content").GetString()!;
                        Expect(body.Contains("ImportantMiddleChange", StringComparison.Ordinal)
                            && !body.Contains("namespace", StringComparison.Ordinal) && !body.Contains("Z.txt", StringComparison.Ordinal),
                            "Hunk crossed a structural boundary.");
                        return ToolStream("gap", "read_output",
                            JsonSerializer.Serialize(new { output_id = preview, field = "diff", offset = first, length = last - first }));
                    case 4:
                        Expect(JsonElement.Parse(LastOutput(input)).GetProperty("data").GetProperty("end").GetInt32() == last,
                            "The omitted range was not completely delivered.");
                        return ToolStream("commit", "commit_patch", JsonSerializer.Serialize(new { preview_id = preview }));
                    case 5:
                        var receipt = JsonElement.Parse(LastOutput(input)).GetProperty("data");
                        Expect(receipt.GetProperty("diffMatchesPreview").GetBoolean() && !receipt.TryGetProperty("diff", out _),
                            "Duplicate diff after commit.");
                        var read = Function("read", "read_file", """{"path":"Sample.cs","start_line":18}""");
                        var build = Function("build", "bash", JsonSerializer.Serialize(new { command = Build, timeout_seconds = 60, verify = true }));
                        return Start(0, "read") + Finish(0, read) + Start(1, "build", "bash") + Finish(1, build) + Completed(read, build);
                    case 6:
                        var summary = input.GetRawText();
                        Expect(!request.TryGetProperty("tools", out _) && summary.Contains("ImportantMiddleChange", StringComparison.Ordinal) &&
                            summary.Contains("Committed", StringComparison.Ordinal) && Guidance(request).Contains("1 passed", StringComparison.Ordinal),
                            "Lost evidence in the standalone summary.");
                        return Answer("Verified.");
                    default:
                        throw new InvalidOperationException();
                }
            }
        };
        using var http = new HttpClient(service);
        var client = new Models.ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "test", maxInputTokens: 12_000);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(token));
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        using var turn = store.Begin(session.Target, "Build a large patch.", editing: true, policy: new(PriorityToolTokens: 2600));
        var result = await new AgentLoop(client, WorkspaceTools.Create(session, true), 6).RunAsync(turn, token);
        Expect(result.Status == TurnStatus.Completed && result.Evidence is { Commits: 1, Passed: 1 } &&
            File.Exists(Path.Combine(files.First, "build", "Sample.dll")), $"Large patch request {index}: {result.Error}");
        var saved = store.Latest().Single().Result;
        var complete = saved.VisibleDiff(preview, 4);
        Expect(saved.VisibleDiff(preview, 2).Length == 2 && saved.VisibleDiff(preview, 3).Length == 3 &&
            complete is [{ Start: 0 }] && complete[0].End == complete[0].Total &&
            saved.Steps[4].Exchanges[0].Result.Content.Contains("ImportantMiddleChange", StringComparison.Ordinal) &&
            JsonElement.Parse(saved.Steps[0].Exchanges[0].Call.Arguments).GetProperty("patch").GetString() == patch,
            "Lost a range, original patch or readback in persisted history.");
        Console.WriteLine("PASS large preview, middle hunk, overlapping reads, revision, readback, build and standalone summary");
    }

    internal static async Task RepairAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        CreateProject(files.First);
        const string broken = "public class Sample { public int Value => missing; }";
        const string fixedLine = "public class Sample { public int Value => 42; }";
        File.WriteAllText(Path.Combine(files.First, "Sample.cs"), broken + "\n");
        var check = JsonSerializer.Serialize(new { command = Build, timeout_seconds = 60, verify = true });
        var patch = $"*** Begin Patch\n*** Update File: Sample.cs\n@@\n-{broken}\n+{fixedLine}\n*** End Patch";
        var index = 0;
        var fixture = new ResponseFixture
        {
            Respond = request =>
            {
                var input = request.GetProperty("input");
                var prompt = Guidance(request);
                switch (++index)
                {
                    case 1:
                        return ToolStream("build", "bash", check);
                    case 2:
                        var diagnostic = LastOutput(input);
                        Expect(diagnostic.Contains("CS0103", StringComparison.Ordinal) &&
                            prompt.Contains("1 failed", StringComparison.Ordinal) &&
                            prompt.Contains("repair", StringComparison.OrdinalIgnoreCase),
                            $"Missing compiler diagnostic or repair guidance: {prompt}\n{diagnostic}");
                        return ToolStream("fix", "apply_patch", JsonSerializer.Serialize(new { patch }));
                    case 3:
                        return CommitPreview(input);
                    case 4:
                        Expect(prompt.Contains("1 pending", StringComparison.Ordinal),
                            "A check from before the commit was treated as current.");
                        return ToolStream("rebuild", "bash", check);
                    case 5:
                        Expect(prompt.Contains("1 passed", StringComparison.Ordinal) &&
                            !request.TryGetProperty("tools", out _), "Missing final verification evidence.");
                        return Answer("Build fixed.");
                    default:
                        throw new InvalidOperationException("Unexpected retry.");
                }
            }
        };
        using var http = new HttpClient(fixture);
        var client = new Models.ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "test");
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(token));
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var result = await new AgentLoop(client, WorkspaceTools.Create(session, true), 5).RunAsync("Fix the build.", token);
        Expect(result.Status == TurnStatus.Completed && result.RequestNumber == 5 &&
            Data(result, 0).GetProperty("exitCode").GetInt32() != 0 && Data(result, 3).GetProperty("exitCode").GetInt32() == 0 &&
            File.ReadAllText(Path.Combine(files.First, "Sample.cs")) == fixedLine + "\n" &&
            File.Exists(Path.Combine(files.First, "build", "Sample.dll")), $"Repair failed: {result.Error}");
        Console.WriteLine("PASS CS0103, reviewed fix, same build exits 0 and produces Sample.dll in 5 requests");
    }

    internal static async Task InterleaveAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        foreach (var root in new[] { files.First, files.Second })
            CreateProject(root);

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
            var build = Operation("bash", JsonSerializer.Serialize(new { command = Build, timeout_seconds = 60 }));
            var wait = Operation("bash", """{"command":": > active; sleep 60; : > late","timeout_seconds":90,"verify":true}""");
            static RecordingModel EditThen(params ModelEvent[][] actions)
            {
                return new RecordingModel
                {
                    Respond = request => request.Number switch
                    {
                        1 => Operation("apply_patch", Preview),
                        2 => Operation("commit_patch", Commit(PreviewId(request))),
                        _ => actions[request.Number - 3]
                    }
                };
            }
            var modelA = EditThen(build, wait);
            var running = new AgentLoop(modelA, WorkspaceTools.Create(first, true)).RunAsync(a, token);
            await WorkspaceChecks.WaitForStartAsync(files.First, "active", running, token);
            ConversationChecks.Reject(() => store.Begin(first.Target, "overlap", resume: firstId));
            Expect(!a.Cancel(b.Snapshot.TurnId) && !a.Steer(b.Snapshot.TurnId, "wrong"),
                "Cross-conversation input changed an active turn.");
            var modelB = EditThen(build, Operation("bash", """{"command":"exit 7"}"""),
                [new TextDelta("Test failed."), new ResponseCompleted()]);
            var result = await new AgentLoop(modelB, WorkspaceTools.Create(second, true)).RunAsync(b, token);
            Expect(result.Status == TurnStatus.Completed && !running.IsCompleted &&
                Data(result, 3).GetProperty("exitCode").GetInt32() == 7, "Parallel test lost its exit status.");
            Expect(a.Cancel(firstTurn), "Could not cancel task A.");
            var cancelled = await running;
            Expect(cancelled.Status == TurnStatus.Cancelled && cancelled.Evidence is { Passed: 0, Pending: 1 } &&
                !File.Exists(Path.Combine(files.First, "late")) &&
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
        var context = followup.Requests[0].Context.Turns[0].Message;
        Expect(done.Status == TurnStatus.Completed && context.Contains("Build alpha", StringComparison.Ordinal) &&
            !context.Contains("Build beta", StringComparison.Ordinal) && context.Contains("Cancelled", StringComparison.Ordinal) &&
            followup.Requests[0].History.IsEmpty && store.Recent(firstId).Count() == 2,
            "Restart inherited a handle, stale request or the wrong conversation.");
        Console.WriteLine("PASS two conversations edit and build .NET projects, cancellation, history and fresh binding");
    }

    private static async Task CheckPreviewAsync(IWorkspaceSession session, string root, CancellationToken token)
    {
        var stale = Commit(Guid.NewGuid());
        var model = new RecordingModel(Operation("commit_patch", stale),
            [.. Call("preview", Preview, "apply_patch"), .. Call("tooEarly", stale, "commit_patch"), new ResponseCompleted()],
            Operation("commit_patch", stale), [new TextDelta("Skipped."), new ResponseCompleted()]);
        var tools = WorkspaceTools.Create(session, true);
        var result = await new AgentLoop(model, tools).RunAsync("Check preview.", token);
        Expect(result.Steps.SelectMany(s => s.Exchanges).Select(e => e.Result.Status).SequenceEqual(
            [ToolStatus.Failed, ToolStatus.Completed, ToolStatus.Failed, ToolStatus.Failed]) &&
            !File.Exists(Path.Combine(root, "Sample.cs")), "Accepted a missing, same-batch or mismatched preview.");

        var id = JsonElement.Parse(result.Steps[1].Exchanges[0].Result.Content).GetProperty("callId").GetGuid();
        var next = new RecordingModel(Operation("commit_patch", Commit(id)), [new TextDelta("Denied."), new ResponseCompleted()]);
        var reused = await new AgentLoop(next, tools).RunAsync("Other turn.", token);
        Expect(reused.Steps[0].Exchanges.Single().Result.Status == ToolStatus.Failed &&
            !File.Exists(Path.Combine(root, "Sample.cs")), "Reused a preview across turns.");

        // The same ID must not be usable twice, even when a failed commit leaves no files behind.
        var path = Path.Combine(root, "conflict.txt");
        var conflict = new RecordingModel
        {
            Respond = request =>
            {
                if (request.Number == 1)
                    return Operation("apply_patch", Preview.Replace("Sample.cs", "conflict.txt", StringComparison.Ordinal));
                if (request.Number == 2)
                    File.WriteAllText(path, "other edit");
                if (request.Number == 3)
                {
                    Expect(File.ReadAllText(path) == "other edit", "A conflict overwrote another edit.");
                    File.Delete(path);
                }
                return request.Number <= 3 ? Operation("commit_patch", Commit(PreviewId(request)))
                    : [new TextDelta("Rejected."), new ResponseCompleted()];
            }
        };
        var attempts = await new AgentLoop(conflict, tools).RunAsync("Commit twice.", token);
        Expect(attempts.Steps[1].Exchanges.Single().Result.Status == ToolStatus.Failed &&
            attempts.Steps[2].Exchanges.Single().Result.Status == ToolStatus.Failed && !File.Exists(path),
            "A failed commit left a live preview.");

        var repeated = new RecordingModel
        {
            Respond = request => request.Number switch
            {
                1 => Operation("apply_patch", Preview.Replace("Sample.cs", "once.txt", StringComparison.Ordinal)),
                2 => [.. Call("one", Commit(PreviewId(request)), "commit_patch"),
                    .. Call("two", Commit(PreviewId(request)), "commit_patch"), new ResponseCompleted()],
                _ => [new TextDelta("Done."), new ResponseCompleted()]
            }
        };
        var once = await new AgentLoop(repeated, tools).RunAsync("Duplicate submission.", token);
        Expect(once.Steps[1].Exchanges is [{ Result.Status: ToolStatus.Completed },
        { Result.Status: ToolStatus.Failed, Result.Content: var failure }] && failure.StartsWith("Use the latest", StringComparison.Ordinal),
            "A second commit reached execution with the same preview.");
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
        var catalog = new Models.ProviderCatalog(settings);
        catalog.SetHarness(catalog.Harness(null, null), new(PriorityToolTokens: 1024));
        string[] select = ["--root", files.First, "--settings", settings];
        // Probe with a temporary credential only. Bash can read same-account files outside the checkout.
        var command = """{"command":"test -z \"$FORMLIGHT_TEST_KEY\" && cat ../credential; cat large.txt; echo tail-marker; exit 7"}""";
        var index = 0;
        var fixture = new ResponseFixture
        {
            Respond = request => ++index switch
            {
                1 => ToolStream("preview", "apply_patch", Preview),
                2 => CommitPreview(request.GetProperty("input")),
                3 => ToolStream("check", "bash", command),
                4 => Answer("Updated Sample.cs. Test failed."),
                5 => Answer("Second turn."),
                _ => throw new InvalidOperationException("Unexpected model request.")
            }
        };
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
        Expect(summary.Split("*** Begin Patch").Length == 2 &&
            summary.Contains("preview_id", StringComparison.Ordinal) &&
            fixture.Requests[2].GetProperty("input").GetRawText().Split("*** Begin Patch").Length == 2,
            "The final summary should include the submitted patch only once.");
        Expect(fixture.Requests[0].GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString())
            .SequenceEqual([.. WorkspaceFixture.AskTools, "apply_patch", "commit_patch", .. WorkspaceFixture.HistoryTools]) &&
            trace.Contains("change=", StringComparison.Ordinal) && trace.Contains("exit=7", StringComparison.Ordinal) &&
            summary.Contains("contextTruncated", StringComparison.Ordinal) && summary.Contains("[redacted]", StringComparison.Ordinal) &&
            summary.Contains("exitCode", StringComparison.Ordinal) && summary.Length < 10000,
            $"Edit receipts, bounded evidence or secret filtering missing: {trace}");

        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        var recorded = store.Latest().Single();
        var changes = recorded.Result.Steps.Take(2).Select(step =>
            JsonElement.Parse(step.Exchanges.Single().Result.Content).GetProperty("data")).ToArray();
        var sent = JsonElement.Parse(LastOutput(fixture.Requests[2].GetProperty("input")));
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
        Expect(request.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString())
            .SequenceEqual([.. WorkspaceFixture.AskTools, .. WorkspaceFixture.HistoryTools]) &&
            request.GetProperty("input")[0].GetRawText().Contains("Updated Sample.cs", StringComparison.Ordinal) &&
            request.GetProperty("input")[0].GetRawText().Contains("tail-marker", StringComparison.Ordinal) &&
            !request.GetProperty("input")[0].GetRawText().Contains("preview_id", StringComparison.Ordinal) &&
            error.ToString().Contains("History | ~", StringComparison.Ordinal) &&
            request.GetProperty("input").GetArrayLength() == 3, "Cross-turn context lost or edit mode persisted.");
        await Execution.GitWorktree.QueryAsync(files.First, token, "symbolic-ref", "HEAD", "refs/heads/other");
        Expect(await Run(["edit", .. select, "--resume", id, "Changed branch"]) == 1 && fixture.Requests.Count == 5 &&
            error.ToString().Contains("Git branch", StringComparison.Ordinal), "Changed branch reached the model.");
        Console.WriteLine("PASS edit and ask via Responses, credential handling, context limits and offline history");
    }

    internal static async Task PatchHistory(CancellationToken token)
    {
        await CheckPatchHistory(token, readAfterCommit: false);
        await CheckPatchHistory(token, readAfterCommit: true);
    }

    private static async Task CheckPatchHistory(CancellationToken token, bool readAfterCommit)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        var longPath = new string('x', 128) + "-last-file.txt";
        var filesToAdd = string.Concat(Enumerable.Range(1, 6).Select(i => $"*** Add File: note{i}.txt\n+test\n"));
        var batch = Patch.Replace("*** End Patch", filesToAdd + $"*** Add File: {longPath}\n+done\n*** End Patch", StringComparison.Ordinal);
        var model = new RecordingModel
        {
            Respond = request => (readAfterCommit, request.Number) switch
            {
                (_, 1) => Operation("apply_patch", readAfterCommit ? JsonSerializer.Serialize(new { patch = batch }) : Preview),
                (true, 2) or (false, 3) => Operation("commit_patch", Commit(PreviewId(request))),
                (true, 3) => Operation("bash", """{"command":"exit 17","verify":true}"""),
                (true, 4) or (false, 2) =>
                    [.. Enumerable.Range(1, 6).SelectMany(i => Call($"read{i}", """{"path":"guide.txt"}""")), new ResponseCompleted()],
                _ => [new TextDelta("Done."), new ResponseCompleted()]
            }
        };
        Guid id;
        using (var turn = store.Begin(session.Target, "Edit.", editing: true))
        {
            id = turn.Snapshot.ConversationId;
            var result = await new AgentLoop(model, WorkspaceTools.Create(session, true)).RunAsync(turn, token);
            Expect(result.Status == TurnStatus.Completed && File.Exists(Path.Combine(files.First, "Sample.cs")), "Edit failed.");
        }
        if (readAfterCommit)
        {
            using var compact = store.Begin(session.Target, "/compact", resume: id);
            using var http = new HttpClient(new ResponseFixture(Answer("Check the build.")));
            var client = Client(http);
            var state = await new AgentLoop(client, []).RunAsync(compact, token);
            var facts = state.Steps.Single().Compaction!.Facts;
            Expect(facts.Contains(longPath, StringComparison.Ordinal) && facts.Contains("\"exitCode\":17", StringComparison.Ordinal) &&
                facts.Contains("1 failed", StringComparison.Ordinal), "Missing last path or failed verification after unrelated reads.");
        }
        using var next = store.Begin(session.Target, "What changed?", resume: id);
        var follow = new RecordingModel([new TextDelta("OK"), new ResponseCompleted()]);
        await new AgentLoop(follow, []).RunAsync(next, token);
        var prior = follow.Requests.Single().Context.Facts;
        Expect(!prior.Contains("apply_patch", StringComparison.Ordinal) && !prior.Contains("preview_id", StringComparison.Ordinal) &&
            prior.Contains("Sample.cs", StringComparison.Ordinal) && prior.Contains("Committed", StringComparison.Ordinal) &&
            prior.Contains("addedLines", StringComparison.Ordinal) && prior.Contains("diffMatchesPreview", StringComparison.Ordinal),
            "Commit facts must stand alone after its preview leaves the history window.");
    }
}
