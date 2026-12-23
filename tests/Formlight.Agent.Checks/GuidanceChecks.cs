using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class GuidanceChecks
{
    private const string Open = """{"name":"build"}""";
    private const string Reference = """{"name":"build","file":"references/guide.md"}""";

    private static string Profile(WorkspaceFixture files, int limit = 16000, string? skills = null)
    {
        var settings = Path.Combine(files.Home, "profile.json");
        File.WriteAllText(settings, JsonSerializer.Serialize(new
        {
            defaultProvider = "fixture",
            skillsDirectory = skills,
            providers = new
            {
                fixture = new
                {
                    protocol = "responses",
                    endpoint = "https://provider.invalid/api",
                    model = "test-choice",
                    maxInputTokens = limit,
                    maxOutputTokens = 1024,
                    apiKeyFile = "credential"
                }
            }
        }));
        File.WriteAllText(Path.Combine(files.Home, "credential"), "dummy-fixture");
        return settings;
    }

    private static string Skill(string root, string name, string description, string body)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "skills", name)).FullName;
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n{body}");
        return dir;
    }

    private static Task<(TurnRecord Record, string Trace)> Ask(string settings, string root,
        ResponseFixture fixture, CancellationToken token, Guid? resume = null, string question = "Inspect this build.")
    {
        return Ask(settings, ["--root", root], fixture, token, resume, question);
    }

    private static async Task<(TurnRecord Record, string Trace)> Ask(string settings, string[] workspace,
        ResponseFixture fixture, CancellationToken token, Guid? resume = null, string question = "Inspect this build.")
    {
        using var http = new HttpClient(fixture);
        using var trace = new StringWriter();
        string[] args = resume is null ? [] : ["--resume", resume.Value.ToString()];
        var result = await new AskCommand(http).RunAsync(
            ["ask", "--settings", settings, .. workspace, "--record", .. args, question],
            TextWriter.Null, trace, token);
        var store = new AgentHome(settings).Store;
        Expect(result == 0, trace.ToString());
        var turn = store.Latest().Single(t => trace.ToString().Contains(t.TurnId.ToString("N"), StringComparison.Ordinal));
        return (turn, trace.ToString());
    }

    private static async Task<TurnRecord> ProjectAsync(WorkspaceFixture files, string settings,
        string[] workspace, CancellationToken token)
    {
        Skill(files.Home, "build", "SHADOWED", "NEVER-GLOBAL");
        Skill(files.Home, "review", "review code", "NEVER-UNUSED");
        Skill(files.Home, "lint", "lint code", "GLOBAL-BODY");
        File.WriteAllText(Path.Combine(files.Home, "AGENTS.md"), "global-test-rule dummy-fixture");
        File.WriteAllText(Path.Combine(files.First, "AGENTS.md"), "first-ninja\nendpoint: invalid\nediting: true");
        File.WriteAllText(Path.Combine(files.Second, "AGENTS.md"), "second-msbuild");
        var first = Skill(Path.Combine(files.First, ".agents"), "build", ">-\n  inspect\n  ninja builds", "FIRST-BODY");
        Skill(Path.Combine(files.Second, ".agents"), "build", "inspect MSBuild", "SECOND-BODY");
        var reference = Directory.CreateDirectory(Path.Combine(first, "references")).FullName;
        File.WriteAllText(Path.Combine(reference, "guide.md"), "FIRST-REFERENCE dummy-fixture");
        var service = new ResponseFixture(ToolStream("skill", "read_skill", Open),
            ToolStream("ref", "read_skill", Reference),
            ToolStream("lint", "read_skill", """{"name":"lint"}"""), Answer("Done."))
        {
            BeforeResponse = (i, _) =>
            {
                if (i == 0)
                    File.WriteAllText(Path.Combine(files.First, "AGENTS.md"), "reloaded-ninja");
                return Task.CompletedTask;
            }
        };
        var (turn, trace) = await Ask(settings, workspace, service, token);
        var requests = service.Requests.Select(r => r.GetRawText()).ToArray();
        Expect(requests.Length == 4 && requests.All(r => r.Contains("global-test-rule", StringComparison.Ordinal) &&
            r.Contains("first-ninja", StringComparison.Ordinal) && r.Contains("inspect ninja builds", StringComparison.Ordinal) &&
            r.Contains("review (global)", StringComparison.Ordinal) && !r.Contains("SHADOWED", StringComparison.Ordinal) &&
            !r.Contains("NEVER-", StringComparison.Ordinal) && !r.Contains("reloaded-ninja", StringComparison.Ordinal) &&
            !r.Contains("SECOND-", StringComparison.Ordinal) &&
            !r.Contains("dummy-fixture", StringComparison.Ordinal)), "Wrong, changed or unselected guidance.");
        Expect(!requests[0].Contains("FIRST-BODY", StringComparison.Ordinal) &&
            requests[1].Contains("FIRST-BODY", StringComparison.Ordinal) &&
            !requests[1].Contains("FIRST-REFERENCE", StringComparison.Ordinal) &&
            requests[2].Contains("FIRST-REFERENCE", StringComparison.Ordinal) &&
            !requests[2].Contains("GLOBAL-BODY", StringComparison.Ordinal) &&
            requests[3].Contains("GLOBAL-BODY", StringComparison.Ordinal), "Wrong disclosure boundary.");
        var initial = service.Requests[0];
        var prefix = initial.GetProperty("input").EnumerateArray().SkipLast(1).Select(i => i.GetRawText()).ToArray();
        Expect(prefix.Any(item => item.Contains("build (project)", StringComparison.Ordinal)) &&
            !prefix.Any(item => item.Contains("project/", StringComparison.Ordinal) || item.Contains("global/", StringComparison.Ordinal)),
            "Rule or skill labels look like workspace paths.");
        Expect(service.Requests.Skip(1).All(r => r.GetProperty("input").EnumerateArray().Take(prefix.Length)
            .Select(i => i.GetRawText()).SequenceEqual(prefix)), "Guidance or task prefix changed after a skill read.");
        Expect(initial.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString())
            .SequenceEqual([.. WorkspaceFixture.AskTools, "read_skill"]) &&
            initial.GetProperty("input")[1].GetProperty("role").ValueEquals("user") &&
            !initial.GetProperty("instructions").GetString()!.Contains("first-ninja", StringComparison.Ordinal) &&
            initial.GetProperty("model").ValueEquals("test-choice"), "Project text changed provider, grants or system instructions.");
        var sent = turn.Result.Diagnostics!.Requests[3].Input!;
        Expect(sent.Parts.Where(p => p.Origin is not null && p.Tokens > 0).Select(p => p.Origin).SequenceEqual(
            ["global/AGENTS.md", "project/AGENTS.md", "skill index", "project/build/SKILL.md",
                "project/build/references/guide.md", "global/lint/SKILL.md"]) &&
            trace.Contains("project/build/SKILL.md", StringComparison.Ordinal) &&
            !trace.Contains("FIRST-BODY", StringComparison.Ordinal), "Lost source, count or CLI redaction.");
        var recording = turn.Result.Recording!;
        Expect(recording.Requests[0].Replay(turn.Result.Steps[0]) == "Matched" &&
            recording.Requests[0].Events.Any(e => e.Tool == "read_skill") &&
            recording.Requests.SelectMany(r => r.Excerpts).All(e => !e.Text.Contains("FIRST-", StringComparison.Ordinal) &&
                !e.Text.Contains("global-test-rule", StringComparison.Ordinal)), "Recording copied a skill or lost the call.");

        return turn;
    }

    internal static async Task ProjectGuidance(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        var settings = Profile(files);
        var turn = await ProjectAsync(files, settings, ["--root", files.First], token);
        var other = new ResponseFixture(ToolStream("skill", "read_skill", Open), Answer("Done."));
        await Ask(settings, files.Second, other, token);
        Expect(other.Requests[1].GetRawText().Contains("second-msbuild", StringComparison.Ordinal) &&
            LastOutput(other.Requests[1].GetProperty("input")).Contains("SECOND-BODY", StringComparison.Ordinal) &&
            !other.Requests[1].GetRawText().Contains("ninja", StringComparison.Ordinal), "Workspace switch reused a skill.");
        var follow = new ResponseFixture(Answer("Resumed."));
        await Ask(settings, files.First, follow, token, turn.ConversationId);
        var body = follow.Requests.Single().GetRawText();
        Expect(body.Contains("reloaded-ninja", StringComparison.Ordinal) && !body.Contains("first-ninja", StringComparison.Ordinal) &&
            !body.Contains("FIRST-", StringComparison.Ordinal), "Stale skill content in resumed request.");
        var compact = new ResponseFixture(Answer("Checkpoint."));
        await Ask(settings, files.First, compact, token, turn.ConversationId, "/compact");
        Expect(!compact.Requests.Single().GetRawText().Contains("ninja", StringComparison.Ordinal) &&
            !compact.Requests.Single().GetRawText().Contains("global-test-rule", StringComparison.Ordinal),
            "A checkpoint loaded guidance.");
    }

    internal static Task RemoteAsync(WorkspaceFixture files, string config, CancellationToken token)
    {
        return ProjectAsync(files, Profile(files), ["--project", "alpha", "--workspace", "main",
            "--minimcp-config", config], token);
    }

    internal static async Task SkillBoundaries(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var custom = Path.Combine(files.Home, "external");
        var skill = Skill(custom, "build", "'build code'", "INDEXED-BODY");
        var source = Path.GetDirectoryName(skill)!;
        var settings = Profile(files, skills: Path.GetRelativePath(files.Home, source));
        var catalog = new ProviderCatalog(settings);
        catalog.Save("new", "https://test.invalid", "test", "another-fixture", false, true);
        catalog.Update(catalog.Choices().Single(c => c.Id == "new"), true);
        Expect(new ProviderCatalog(settings).SkillsDirectory == source, "Provider edit forgot the custom library.");
        File.WriteAllText(Path.Combine(skill, "private.key"), "FORBIDDEN");
        File.WriteAllText(Path.Combine(source, "outside.md"), "FORBIDDEN");
        File.WriteAllText(Path.Combine(skill, "late.md"), "late reference");
        var nested = Directory.CreateDirectory(Path.Combine(skill, "nested"));
        File.WriteAllText(Path.Combine(nested.FullName, "SKILL.md"), "a reference with the same basename");
        var unopened = Skill(custom, "nested", "a separate skill", "unopened");
        File.WriteAllText(Path.Combine(unopened, "private.md"), "FORBIDDEN");
        Skill(custom, "lazy", "header only", "DO-NOT-LOAD\0");
        var invalid = Skill(custom, "broken", "bad", "FORBIDDEN");
        File.WriteAllText(Path.Combine(invalid, "SKILL.md"), "no front matter\nFORBIDDEN");
        if (OperatingSystem.IsLinux())
            File.CreateSymbolicLink(Path.Combine(skill, "link.md"), Path.Combine(source, "outside.md"));
        string[] paths = ["../outside.md", "private.key", "link.md", "/outside.md", @"..\outside.md", "a:stream.md", ".git/log.md"];
        var reads = paths.Select((file, i) => Function($"bad{i}", "read_skill",
            JsonSerializer.Serialize(new { name = "build", file }))).ToArray();
        var batch = string.Concat(reads.Select((item, i) => Start(i, $"bad{i}", "read_skill") + Finish(i, item))) +
            Completed(reads);
        var service = new ResponseFixture(ToolStream("early", "read_skill", """{"name":"build","file":"late.md"}"""),
            ToolStream("skill", "read_skill", Open), batch,
            ToolStream("nested", "read_skill", """{"name":"build","file":"nested/SKILL.md"}"""),
            ToolStream("other", "read_skill", """{"name":"nested","file":"private.md"}"""), Answer("Done."));
        var (turn, _) = await Ask(settings, files.First, service, token);
        Expect(service.Requests[0].GetRawText().Contains("lazy (global)", StringComparison.Ordinal) &&
            !service.Requests[0].GetRawText().Contains("DO-NOT-LOAD", StringComparison.Ordinal),
            "A malformed unselected body affected front matter discovery.");
        Expect(turn.Result.Steps[0].Exchanges.Single().Result.Status == ToolStatus.Failed &&
            turn.Result.Steps[1].Exchanges.Single().Result.SkillSource == "global/build/SKILL.md" &&
            turn.Result.Steps[2].Exchanges.All(e => e.Result.Status == ToolStatus.Failed) &&
            turn.Result.Steps[3].Exchanges.Single().Result.Status == ToolStatus.Completed &&
            turn.Result.Steps[4].Exchanges.Single().Result.Status == ToolStatus.Failed &&
            service.Requests.All(r => !r.GetRawText().Contains("FORBIDDEN", StringComparison.Ordinal) &&
                !r.GetRawText().Contains("late reference", StringComparison.Ordinal)), "Unlisted or escaping resource read.");
        var replaced = new ResponseFixture(ToolStream("skill", "read_skill", Open), Answer("Done."))
        {
            BeforeResponse = (_, _) =>
            {
                Skill(custom, "build", "replacement", "FORBIDDEN");
                return Task.CompletedTask;
            }
        };
        await Ask(settings, files.First, replaced, token, turn.ConversationId);
        Expect(!replaced.Requests.Last().GetRawText().Contains("FORBIDDEN", StringComparison.Ordinal), "Replaced skill read.");
    }

    internal static async Task SkillPages(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var settings = Profile(files);
        var padding = string.Concat(Enumerable.Repeat("a1b2", 2000));
        Skill(files.Home, "build", "build code", padding + "\nUNIQUE-PAGE\n" + padding);
        var service = new ResponseFixture
        {
            Respond = request =>
            {
                var input = request.GetProperty("input");
                if (!input.EnumerateArray().Any(i => i.TryGetProperty("output", out _)))
                    return ToolStream("one", "read_skill", Open);
                var result = JsonElement.Parse(LastOutput(input));
                if (result.TryGetProperty("outputId", out var saved))
                {
                    Expect(result.GetProperty("contextTruncated").GetBoolean() &&
                        !LastOutput(input).Contains("UNIQUE-PAGE", StringComparison.Ordinal), "Expected an omitted range.");
                    var query = new { output_id = saved.GetGuid(), field = "content", start_line = 6, end_line = 6 };
                    return ToolStream("two", "read_output", JsonSerializer.Serialize(query));
                }
                Expect(result.GetProperty("data").GetProperty("content").GetString()!.Trim() == "UNIQUE-PAGE",
                    "Wrong page of skill text.");
                return Answer("Verified.");
            }
        };
        var (turn, _) = await Ask(settings, files.First, service, token);
        var parts = turn.Result.Diagnostics!.Requests[2].Input!.Parts.Where(p => p.Origin == "global/build/SKILL.md").ToArray();
        Expect(parts.Length == 2 && parts[0].Note is not null &&
            turn.Result.Recording!.Requests.SelectMany(r => r.Excerpts).All(e => !e.Text.Contains("UNIQUE-PAGE", StringComparison.Ordinal)),
            "Skill paging lost the source or copied a reference into recording.");
        var next = new ResponseFixture(Answer("Resumed."));
        await Ask(settings, files.First, next, token, turn.ConversationId);
        Expect(!next.Requests.Single().GetRawText().Contains("UNIQUE-PAGE", StringComparison.Ordinal),
            "A skill page escaped its turn.");
    }

    internal static async Task GuidanceBudget(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var settings = Profile(files, limit: 4096);
        File.WriteAllText(Path.Combine(files.First, "AGENTS.md"), string.Concat(Enumerable.Repeat("review this\n", 1024)) + "END-RULE");
        for (var i = 0; i < 40; i++)
            Skill(Path.Combine(files.First, ".agents"), $"check-{i:00}", new string('x', 600), "OMITTED-BODY");
        var service = new ResponseFixture(ToolStream("missing", "read_skill", """{"name":"check-39"}"""), Answer("OK"));
        var (turn, _) = await Ask(settings, files.First, service, token);
        var sent = turn.Result.Diagnostics!.Requests[0].Input!;
        var index = sent.Parts.Single(p => p.Origin == "skill index");
        Expect(index.Tokens is > 0 and < 450 && index.Note!.Contains("省略", StringComparison.Ordinal) &&
            sent.Parts.Single(p => p.Origin == "project/AGENTS.md") is { Note: not null, Tokens: < 560 } &&
            !service.Requests[0].GetRawText().Contains("END-RULE", StringComparison.Ordinal) &&
            !service.Requests[0].GetRawText().Contains("check-39", StringComparison.Ordinal) &&
            turn.Result.Steps[0].Exchanges.Single().Result.Status == ToolStatus.Failed, "Catalog or rules exceeded budget.");
    }
}
