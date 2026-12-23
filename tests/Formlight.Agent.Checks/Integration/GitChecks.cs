using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Execution;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks.Integration;

internal sealed partial class GitChecks(CancellationToken token)
{
    private const string Good = "static int Last(int[] a) => a[a.Length - 1];";
    private const string Bad = "static int Last(int[] a) => a[a.Length];";
    private const string Clean = """{"findings":[],"limitations":"静态检查，未运行测试。"}""";
    private const string Defects = """
        {"findings":[
          {"severity":"P2","path":"Bounds.cs","line":2,"issue":"除零","evidence":"输入 0 时抛出异常","verify":"调用 Divide(0)"},
          {"severity":"P1","path":"Bounds.cs","line":1,"issue":"数组越界","evidence":"索引等于长度","verify":"传入单元素数组"}
        ],"limitations":"静态检查，未运行测试。"}
        """;

    private async Task<string> Git(string root, params string[] args)
    {
        var report = await GitWorktree.QueryAsync(root, token, ["-c", "user.name=Fixture", "-c",
            "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", .. args]);
        Expect(report.ExitStatus.ExitCode == 0, $"Git {args[0]} failed.");
        return report.StandardOutput.TrimEnd();
    }

    private async Task InitAsync(string root)
    {
        Directory.CreateDirectory(root);
        await Git(root, "init", "-q", "-b", "main");
    }

    internal async Task<string> SeedAsync(string root)
    {
        await InitAsync(root);
        File.WriteAllText(Path.Combine(root, "Bounds.cs"), Good + "\n");
        File.WriteAllText(Path.Combine(root, "start file.txt"), "move me\n");
        await Git(root, "add", "--", "Bounds.cs", "start file.txt");
        await Git(root, "commit", "-qm", "initial");
        return await Git(root, "rev-parse", "HEAD");
    }

    private async Task<(int Exit, string Answer, string Log)> RunAsync(WorkspaceFixture files,
        ResponseFixture fixture, string verb, params string[] args)
    {
        var key = Path.Combine(files.Home, "credential");
        File.WriteAllText(key, "dummy-fixture");
        File.WriteAllText(files.Settings, ProfileJson(new
        {
            protocol = "responses",
            endpoint = "https://provider.invalid/api",
            model = "fixture",
            apiKeyFile = key
        }));
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var http = new HttpClient(fixture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var result = await new AskCommand(http).RunAsync([verb, "--root", files.First, "--settings", files.Settings, .. args],
            output, error, timeout.Token);
        return (result, output.ToString(), error.ToString());
    }

    internal static void ExpectReviewTools(JsonElement body)
    {
        var tools = body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
        Expect(tools.Contains("read_file") && tools.Contains("read_output") &&
            tools.All(name => name is "read_file" or "read_output" or "read_skill"), "Unexpected read-only review tools.");
    }

    internal async Task ReviewComparisons()
    {
        using var files = new WorkspaceFixture();
        var root = files.First;
        var original = await SeedAsync(root);
        var none = new ResponseFixture();
        var empty = await RunAsync(files, none, "review");
        Expect(empty.Exit != 0 && none.Requests.Count == 0 && empty.Log.Contains("没有差异", StringComparison.Ordinal),
            $"Unexpected empty review: {empty.Log}");
        await Git(root, "checkout", "-qb", "topic");
        var path = Path.Combine(root, "Bounds.cs");
        File.WriteAllText(path, Bad + "\nstatic int Divide(int n) => 6 / n;\n");
        await Git(root, "commit", "-am", "introduce two defects");
        var tip = await Git(root, "rev-parse", "HEAD");
        File.WriteAllText(path, Good + "\n");
        await Git(root, "add", "Bounds.cs");
        File.AppendAllText(path, "// working-only\n");
        File.WriteAllText(Path.Combine(root, "note 空格.txt"), "new-untracked");
        await Git(root, "mv", "start file.txt", "renamed.txt");
        var state = await Git(root, "status", "--porcelain=v2", "-z");
        string[][] selectors = [["--commit", tip[..9]], ["--base", "main"]];
        foreach (var selector in selectors)
        {
            var service = new ResponseFixture(Answer(Defects));
            var report = await RunAsync(files, service, "review", selector);
            Expect(report.Exit == 0 && report.Log.Contains(original, StringComparison.Ordinal) && report.Log.Contains(tip, StringComparison.Ordinal),
                $"Reference mismatch: {report.Log}");
            var wire = service.Requests.Single();
            var input = wire.GetProperty("input").GetRawText();
            Expect(input.Contains("a[a.Length]", StringComparison.Ordinal) && !input.Contains("working-only", StringComparison.Ordinal)
                && !input.Contains("new-untracked", StringComparison.Ordinal), "Historical review used current files.");
            ExpectReviewTools(wire);
            var answer = report.Answer.ReplaceLineEndings("\n");
            Expect(answer.IndexOf("[P1]", StringComparison.Ordinal) >= 0 &&
                answer.IndexOf("[P2]", StringComparison.Ordinal) > answer.IndexOf("[P1]", StringComparison.Ordinal) &&
                answer.Contains("[P1] 数组越界\n\n`Bounds.cs:1`　索引等于长度\n\n**验证建议**　传入单元素数组", StringComparison.Ordinal) &&
                answer.Contains("[P2] 除零\n\n`Bounds.cs:2`　输入 0 时抛出异常\n\n**验证建议**　调用 Divide(0)", StringComparison.Ordinal) &&
                answer.Contains("未运行测试", StringComparison.Ordinal), "Lost or misordered a replayed finding.");
        }

        var serviceClean = new ResponseFixture(Answer(Clean));
        var clean = await RunAsync(files, serviceClean, "review", "--commit", original);
        Expect(clean.Exit == 0 && clean.Answer.Contains("未报告明确问题", StringComparison.Ordinal) &&
            !clean.Answer.Contains("[P", StringComparison.Ordinal) &&
            serviceClean.Requests.Single().GetRawText().Contains("a.Length - 1", StringComparison.Ordinal), $"Root control: {clean.Log}");
        var local = new ResponseFixture(Answer(Clean));
        var working = await RunAsync(files, local, "review");
        var sent = local.Requests.Single().GetRawText();
        Expect(working.Exit == 0 && sent.Contains("Staged", StringComparison.Ordinal) && sent.Contains("Unstaged", StringComparison.Ordinal)
            && sent.Contains("working-only", StringComparison.Ordinal) && sent.Contains("new-untracked", StringComparison.Ordinal)
            && sent.Contains("renamed.txt", StringComparison.Ordinal) && await Git(root, "status", "--porcelain=v2", "-z") == state,
            "Missing layer, rename or untracked evidence, or review wrote to Git.");

        var store = new AgentHome(files.Settings).Store;
        var review = store.Latest().Single(t => t.Review?.Target.Branch == "main");
        File.WriteAllText(Path.Combine(root, "later.txt"), "FRESH_COMPARISON");
        await Git(root, "add", "later.txt");
        await Git(root, "commit", "-qm", "advance topic", "--only", "--", "later.txt");
        var advanced = await Git(root, "rev-parse", "HEAD");
        var follow = new ResponseFixture(Answer(Clean));
        var continued = await RunAsync(files, follow, "ask", "--resume", review.ConversationId.ToString(), "继续");
        var current = store.Recent(review.ConversationId).First();
        Expect(continued.Exit == 0 && current.Sequence == 2 && current.Review?.Target == review.Review!.Target &&
            current.Review.Revision == advanced && !current.Editing && current.ReviewedTurn is null &&
            follow.Requests.Single().GetRawText().Contains("FRESH_COMPARISON", StringComparison.Ordinal) &&
            !follow.Requests.Single().GetRawText().Contains("working-only", StringComparison.Ordinal),
            "An explicit continuation lost its branch comparison or inherited an approval.");
        ExpectReviewTools(follow.Requests.Single());
    }

    internal async Task ReviewBoundaries()
    {
        using var files = new WorkspaceFixture();
        var repo = files.First;
        Directory.CreateDirectory(repo);
        var noGit = await RunAsync(files, new(), "review");
        Expect(noGit.Exit == 1 && noGit.Log.Contains("Git", StringComparison.Ordinal), "Non-repository accepted.");
        var ordinary = await RunAsync(files, new(Answer("Done")), "ask", "Question");
        var saved = new AgentHome(files.Settings).Store.Latest().Single();
        Expect(ordinary.Exit == 0 && saved.Result.Changes is { End: null, Warning: not null }, "Missing non-Git note.");
        await SeedAsync(repo);
        var bad = await RunAsync(files, new(), "review", "--commit", "HEAD:Bounds.cs");
        var both = await RunAsync(files, new(), "review", "--commit", "HEAD", "--base", "main");
        Expect(bad.Exit == 1 && both.Exit == 2, "Ambiguous or invalid revision accepted.");
        File.AppendAllText(Path.Combine(repo, "Bounds.cs"), "// dummy-fixture\n");
        var inner = Directory.CreateDirectory(Path.Combine(repo, "config")).FullName;
        File.WriteAllText(Path.Combine(inner, ".env.local"), "PRIVATE_FILE");
        await Git(repo, "add", "-f", "config/.env.local");
        File.WriteAllText(Path.Combine(repo, "long.txt"), new string('a', 18_000) + "UNSENT_TAIL");
        var service = new ResponseFixture(Answer(Defects.Replace("Bounds.cs", "absent.txt", StringComparison.Ordinal)));
        var invalid = await RunAsync(files, service, "review");
        var body = service.Requests.Single().GetRawText();
        Expect(!body.Contains("PRIVATE_FILE", StringComparison.Ordinal), "Nested private file exposed.");
        Expect(body.Contains("[redacted]", StringComparison.Ordinal), "Missing redaction.");
        Expect(!body.Contains("UNSENT_TAIL", StringComparison.Ordinal) && invalid.Log.Contains("Omitted: long.txt", StringComparison.Ordinal),
            "Truncated untracked file had no omission notice.");
        Expect(invalid.Exit == 1 && invalid.Log.Contains("InvalidResponse", StringComparison.Ordinal), "Invented path accepted.");
        await Git(repo, "add", "--", "long.txt");
        var staged = new ResponseFixture(Answer(Clean));
        var tracked = await RunAsync(files, staged, "review", "Staged long diff");
        var scope = new AgentHome(files.Settings).Store.Latest().Single(t => t.Prompt == "Staged long diff").Review!;
        Expect(tracked.Exit == 0 && scope.Included.Contains("long.txt") && tracked.Log.Contains("Omitted: long.txt", StringComparison.Ordinal) &&
            !staged.Requests.Single().GetRawText().Contains("UNSENT_TAIL", StringComparison.Ordinal),
            "Stripping Git metadata lost the truncation notice.");
        File.AppendAllText(Path.Combine(repo, "long.txt"), "working\n");
        var panel = await RunAsync(files, new(Answer("Done")), "ask", "Check large changes");
        var changes = new AgentHome(files.Settings).Store.Latest().Single(t => t.Prompt == "Check large changes").Result.Changes;
        Expect(panel.Exit == 0 && changes?.Warning is { } warning && warning.Contains("暂存区", StringComparison.Ordinal)
            && warning.Contains("工作区", StringComparison.Ordinal) && !changes.Staged.Contains("UNSENT_TAIL", StringComparison.Ordinal),
            "Missing layer-specific truncation warning.");
        var forbidden = new ResponseFixture(ToolStream("forbidden", "bash", """{"command":"touch unexpected"}"""));
        var write = await RunAsync(files, forbidden, "review");
        ExpectReviewTools(forbidden.Requests.Single());
        Expect(write.Exit == 1 && write.Log.Contains("InvalidResponse", StringComparison.Ordinal) &&
            !File.Exists(Path.Combine(repo, "unexpected")), "Review did not reject an unauthorized call.");
    }

    internal async Task ReviewPathScope()
    {
        using var files = new WorkspaceFixture();
        var root = files.First;
        await SeedAsync(root);
        var config = Path.Combine(root, "config");
        var child = Path.Combine(config, "fixture.key");
        Directory.CreateDirectory(config);
        File.WriteAllText(child, "PRIVATE_CHILD\n");
        await Git(root, "add", "-f", "config/fixture.key");
        await Git(root, "commit", "-qm", "private fixture");
        await Git(root, "checkout", "-qb", "topic");
        File.Delete(child);
        Directory.Delete(config);
        File.WriteAllText(config, "now a file\n");
        File.AppendAllText(Path.Combine(root, "Bounds.cs"), "// allowed-change\n");
        await Git(root, "add", "-A");

        await CheckReview("staged");
        var panel = await PanelAsync(files);
        Expect(panel.Warning is not null && panel.Staged.Contains("allowed-change", StringComparison.Ordinal) &&
            !panel.Staged.Contains("PRIVATE_CHILD", StringComparison.Ordinal), "Panel archived a filtered child or lost an unrelated path.");
        await Git(root, "commit", "-qm", "directory to file");
        await CheckReview("commit", "--commit", "HEAD");
        await CheckReview("branch", "--base", "main");

        // The current worktree need not match either side of a historical comparison.
        File.Delete(config);
        Directory.CreateDirectory(config);
        File.WriteAllText(child, "PRIVATE_CHILD\n");
        File.AppendAllText(Path.Combine(root, "Bounds.cs"), "// allowed-change\n");
        await Git(root, "add", "-Af");
        await Git(root, "commit", "-qm", "file to directory");
        File.Delete(child);
        Directory.Delete(config);
        await CheckReview("reverse", "--commit", "HEAD");

        async Task CheckReview(string label, params string[] selectors)
        {
            var service = new ResponseFixture(Answer(Clean));
            var report = await RunAsync(files, service, "review", [.. selectors, label]);
            var wire = service.Requests.Single().GetRawText();
            var scope = new AgentHome(files.Settings).Store.Latest().Single(t => t.Prompt == label).Review!;
            Expect(report.Exit == 0 && wire.Contains("allowed-change", StringComparison.Ordinal) &&
                !wire.Contains("PRIVATE_CHILD", StringComparison.Ordinal) && !wire.Contains("fixture.key", StringComparison.Ordinal) &&
                scope.Included is ["Bounds.cs"] && scope.Omitted.Any(s => s.StartsWith("config ·", StringComparison.Ordinal)),
                $"{label}: review accepted a directory pathspec as an exact file or omitted the control.");
        }
    }

    internal async Task ReviewReplacement()
    {
        using var files = new WorkspaceFixture();
        var root = files.First;
        await SeedAsync(root);
        await Git(root, "rm", "--cached", "--", "start file.txt");
        File.WriteAllText(Path.Combine(root, "start file.txt"), "replacement-text\n");
        var service = new ResponseFixture(Answer(Clean));
        var report = await RunAsync(files, service, "review");
        var wire = service.Requests.Single().GetRawText();
        Expect(report.Exit == 0 && wire.Contains("-move me", StringComparison.Ordinal) &&
            wire.Contains("replacement-text", StringComparison.Ordinal), "Review lost a staged deletion or untracked replacement.");
        var panel = await PanelAsync(files);
        Expect(panel.Files is [{ Before: "D?", After: "D?", Changed: false }] && panel.Staged.Contains("-move me", StringComparison.Ordinal)
            && !panel.Staged.Contains("replacement-text", StringComparison.Ordinal) && panel.Working.Length == 0,
            "Panel lost the index deletion or archived untracked content.");
        File.WriteAllBytes(Path.Combine(root, "start file.txt"), [0xff, 0, 0xff]);
        var binary = new ResponseFixture(Answer(Clean));
        var partial = await RunAsync(files, binary, "review");
        Expect(partial.Exit == 0 && binary.Requests.Single().GetRawText().Contains("-move me", StringComparison.Ordinal) &&
            partial.Log.Contains("Omitted: start file.txt", StringComparison.Ordinal), "An unreadable replacement hid its staged deletion.");
    }

    internal async Task ReviewUnverifiedWorktree()
    {
        using var files = new WorkspaceFixture();
        var root = files.First;
        await SeedAsync(root);
        var path = Path.Combine(root, "Bounds.cs");
        File.AppendAllText(path, "// verified-index\n");
        await Git(root, "add", "--", "Bounds.cs");
        File.AppendAllText(path, "// UNVERIFIED_BODY" + new string('z', 256 * 1024));
        File.AppendAllText(Path.Combine(root, "start file.txt"), "known-working\n");
        var service = new ResponseFixture(Answer(Clean));
        var report = await RunAsync(files, service, "review");
        var wire = service.Requests.Single().GetRawText();
        Expect(report.Exit == 0 && wire.Contains("verified-index", StringComparison.Ordinal) && wire.Contains("known-working", StringComparison.Ordinal)
            && !wire.Contains("UNVERIFIED_BODY", StringComparison.Ordinal) && report.Log.Contains("Omitted: Bounds.cs", StringComparison.Ordinal),
            "An unverifiable worktree was sent or discarded unrelated evidence.");
        // Change bytes while keeping both the length and Git's MM state unchanged.
        var panel = await PanelAsync(files, () =>
        {
            using var stream = File.OpenWrite(path);
            stream.Position = stream.Length - 1;
            stream.WriteByte((byte)'x');
        });
        Expect(panel.Warning is not null && panel.Files.Single(f => f.Path == "Bounds.cs") is { Before: "MM", After: "MM", Changed: null } &&
            panel.Staged.Contains("verified-index", StringComparison.Ordinal) && panel.Working.Contains("known-working", StringComparison.Ordinal) &&
            !panel.Working.Contains("UNVERIFIED_BODY", StringComparison.Ordinal), "Panel trusted an unknown fingerprint or discarded other layers.");
    }

    private async Task<GitChanges> PanelAsync(WorkspaceFixture files, Action? duringTurn = null)
    {
        var service = new ResponseFixture
        {
            Respond = _ =>
            {
                duringTurn?.Invoke();
                return Answer("Done");
            }
        };
        var result = await RunAsync(files, service, "ask", "Panel");
        Expect(result.Exit == 0 && !service.Requests.Single().GetRawText().Contains("PRIVATE_CHILD", StringComparison.Ordinal),
            $"Ordinary prompt contained local panel data or failed: {result.Log}");
        return new AgentHome(files.Settings).Store.Latest().Single(t => t.Prompt == "Panel").Result.Changes!;
    }

    internal async Task GitAttribution()
    {
        using var files = new WorkspaceFixture();
        var root = files.First;
        await SeedAsync(root);
        var path = Path.Combine(root, "Bounds.cs");
        File.AppendAllText(path, "// staged\n");
        await Git(root, "add", "Bounds.cs");
        File.AppendAllText(path, "// working\n");
        File.WriteAllText(Path.Combine(root, "before.txt"), "already here");
        await Git(root, "mv", "start file.txt", "renamed.txt");
        const string patch = "*** Begin Patch\n*** Add File: patch.txt\n+receipt\n*** End Patch";
        var index = 0;
        var service = new ResponseFixture
        {
            Respond = body => ++index switch
            {
                1 => ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch })),
                2 => CommitPreview(body.GetProperty("input")),
                3 => ToolStream("bash", "bash", """{"command":"echo from-bash >> Bounds.cs && echo hi > added.txt"}"""),
                _ => Answer("Done.")
            }
        };
        var edit = await RunAsync(files, service, "edit", "Test changes");
        var saved = new AgentHome(files.Settings).Store.Latest().Single();
        var changes = saved.Result.Changes!;
        var commit = JsonElement.Parse(saved.Result.Steps[1].Exchanges.Single().Result.Content).GetProperty("data").GetProperty("commit");
        Expect(edit.Exit == 0 && changes.Warning is null && changes.Working.Contains("from-bash", StringComparison.Ordinal)
            && changes.Staged.Contains("// staged", StringComparison.Ordinal), $"No actual Git layers: {edit.Log}");
        Expect(changes.Files.Single(c => c.Path == "Bounds.cs") is { Before: "MM", After: "MM", Changed: true, VerifiedPatch: null } &&
            changes.Files.Single(c => c.Path == "renamed.txt") is { Previous: "start file.txt", Changed: false } &&
            changes.Files.Single(c => c.Path == "before.txt") is { Changed: false } &&
            changes.Files.Single(c => c.Path == "patch.txt").VerifiedPatch == commit.GetProperty("changeId").GetGuid() &&
            changes.Files.Single(c => c.Path == "added.txt") is { Before: null, After: "??", VerifiedPatch: null },
            "Lost old changes, rename or verified transaction, or falsely attributed a shell write.");
        var second = 0;
        var concurrent = new ResponseFixture
        {
            Respond = body =>
            {
                if (++second == 1)
                {
                    return ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new
                    {
                        patch = "*** Begin Patch\n*** Update File: patch.txt\n@@\n-receipt\n+confirmed\n*** End Patch"
                    }));
                }
                if (second == 2)
                    return CommitPreview(body.GetProperty("input"));
                File.WriteAllText(Path.Combine(root, "patch.txt"), "different");
                return Answer("Done.");
            }
        };
        var external = await RunAsync(files, concurrent, "edit", "Concurrent update");
        var last = new AgentHome(files.Settings).Store.Latest().Single(t => t.Prompt == "Concurrent update");
        Expect(external.Exit == 0 && last.Result.Evidence?.Commits == 1 &&
            last.Result.Changes!.Files.Single(c => c.Path == "patch.txt") is { Changed: true, VerifiedPatch: null },
            "External update retained false patch proof or hid a confirmed transaction.");
    }
}
