using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Hosting;
using Formlight.Execution;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks.Integration;

internal static class GitChecks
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

    private static async Task<string> Git(string root, params string[] args)
    {
        var report = await GitWorktree.QueryAsync(root, default, ["-c", "user.name=Fixture", "-c",
            "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", .. args]);
        Expect(report.ExitStatus.ExitCode == 0, $"Git {args[0]} failed.");
        return report.StandardOutput.TrimEnd();
    }

    internal static async Task<string> SeedAsync(string root)
    {
        Directory.CreateDirectory(root);
        await Git(root, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(root, "Bounds.cs"), Good + "\n");
        File.WriteAllText(Path.Combine(root, "start file.txt"), "move me\n");
        await Git(root, "add", "--", "Bounds.cs", "start file.txt");
        await Git(root, "commit", "-qm", "initial");
        return await Git(root, "rev-parse", "HEAD");
    }

    private static async Task<(int Exit, string Answer, string Log)> RunAsync(WorkspaceFixture files,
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
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var result = await new AskCommand(http).RunAsync([verb, "--root", files.First, "--settings", files.Settings, .. args],
            output, error, timeout.Token);
        return (result, output.ToString(), error.ToString());
    }

    internal static async Task ReviewComparisons()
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
            Expect(wire.GetProperty("tools").EnumerateArray().All(t => t.GetProperty("name").GetString() is
                "read_file" or "read_output" or "read_skill"), "Review exposed write tools.");
            Expect(report.Answer.IndexOf("[P1]", StringComparison.Ordinal) >= 0 &&
                report.Answer.IndexOf("[P2]", StringComparison.Ordinal) > report.Answer.IndexOf("[P1]", StringComparison.Ordinal) &&
                report.Answer.Contains("Bounds.cs:1", StringComparison.Ordinal) && report.Answer.Contains("Divide(0)", StringComparison.Ordinal) &&
                report.Answer.Contains("未运行测试", StringComparison.Ordinal), "Lost or misordered a replayed finding.");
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
    }

    internal static async Task ReviewBoundaries()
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
        var write = await RunAsync(files, new(ToolStream("forbidden", "bash", """{"command":"touch unexpected"}""")), "review");
        Expect(write.Exit == 1 && !File.Exists(Path.Combine(repo, "unexpected")), "Review dispatched a side effect.");
    }

    internal static async Task GitAttribution()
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
        Expect(edit.Exit == 0 && changes.Warning is null && changes.Working.Contains("from-bash", StringComparison.Ordinal)
            && changes.Staged.Contains("// staged", StringComparison.Ordinal), $"No actual Git layers: {edit.Log}");
        Expect(changes.Files.Single(c => c.Path == "Bounds.cs") is { Before: "MM", After: "MM", Changed: true, VerifiedPatch: null } &&
            changes.Files.Single(c => c.Path == "renamed.txt") is { Previous: "start file.txt", Changed: false } &&
            changes.Files.Single(c => c.Path == "before.txt") is { Changed: false } &&
            changes.Files.Single(c => c.Path == "patch.txt") is { VerifiedPatch: not null } &&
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
