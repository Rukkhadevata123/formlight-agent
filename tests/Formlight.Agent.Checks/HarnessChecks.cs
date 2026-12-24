using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class HarnessChecks
{
    private const string Preference = "PREFER-EXACT-TEST-NAMES";

    internal static async Task HarnessLayers(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        var path = files.Settings;
        var options = await ConfigureAsync(path, token, "--root", files.First, "--workspace", "other", files.Second);
        var catalog = options.Providers;
        var first = options.Workspaces.Find("local")!;
        var other = options.Workspaces.Find("other")!;
        var original = catalog.Harness(first.Root, first.Identity);
        var defaults = original.Preview(null);
        Expect(defaults with { Report = [] } == HarnessPolicy.Default, "Default harness limits changed.");
        var user = new HarnessOverrides(CompactAtPercent: 65, SummaryTokens: 4096, CompactPrompt: Preference,
            SkillDescriptionTokens: 77, ToolBatchTokens: 5000);
        catalog.SetHarness(original, user: user);
        Reject(() => catalog.SetHarness(original, project: new(RepeatLimit: 3)));
        var global = catalog.Harness(first.Root, first.Identity);
        var before = File.ReadAllBytes(path);
        foreach (var invalid in new HarnessOverrides[]
        {
            new(CompactAtPercent: 101), new(RepeatLimit: 0), new(InstructionTokens: -1),
            new(FactChars: 0), new(SkillIndexTokens: 0), new(CompactPrompt: new string('x', 2049))
        })
        {
            Reject(() => catalog.SetHarness(global, user: invalid));
        }
        Reject(() => catalog.SetHarness(global, user: new(RepeatLimit: 9), project: new(CompactPrompt: "unsafe")));
        Reject(() => catalog.SetHarness(catalog.Harness(), project: new(RepeatLimit: 3)));
        Expect(before.SequenceEqual(File.ReadAllBytes(path)), "Invalid edits changed the file.");
        catalog.SetHarness(global, project: new(CompactAtPercent: 75, OmitSkillDescriptions: true, RepeatLimit: 3,
            UseMemories: false, ProposeMemories: true));
        catalog.SetPreset(catalog.Choices().Single(), "small", new(Window: 4608, Output: 512, Requests: 5));
        var reopened = new ProviderCatalog(path);
        var preset = reopened.Choices().Single(p => p.Preset == "small");
        var project = reopened.Harness(first.Root, first.Identity);
        var active = project.Resolve(preset, editing: true, effort: "omit");
        var reviewActive = project.Resolve(preset, editing: false, effort: "omit", reviewing: true);
        Expect(active is
        {
            CompactAtPercent: 75, SummaryTokens: 512, ToolBatchTokens: 1365,
            ToolItemTokens: 1365, InstructionTokens: 512, SkillIndexTokens: 409, SkillDescriptionTokens: 0, RepeatLimit: 3,
            UseMemories: false, ProposeMemories: true
        } &&
            !reviewActive.ProposeMemories &&
            reviewActive.Report.Single(s => s.Name == "proposeMemories") is { Value: "False", Adjustment: not null } &&
            active.Report.Single(s => s.Name == "useMemories") is { Source: "project", Value: "False" } &&
            active.Report.Single(s => s.Name == "summaryTokens") is { Source: "user", Adjustment: not null } &&
            active.Report.Single(s => s.Name == "compactAtPercent").Source == "project" &&
            active.Report.Single(s => s.Name == "reasoningEffort").Source == "turn" &&
            active.Report.Single(s => s.Name == "maxRequests") is { Source: "preset", Value: "5" } &&
            !JsonSerializer.Serialize(active).Contains(Preference, StringComparison.Ordinal), "Effective values or provenance incorrect.");
        foreach (var outside in new[] { reopened.Harness(), reopened.Harness(other.Root, other.Identity),
            reopened.Harness(first.Root, other.Identity), reopened.Harness(other.Root, first.Identity) })
        {
            Expect(outside.Preview(null) is
            {
                CompactAtPercent: 65, SkillDescriptionTokens: 77, RepeatLimit: 2,
                UseMemories: true, ProposeMemories: true
            },
                "Workspace settings leaked to a different path or checkout.");
        }
        reopened.SetHarness(project, project: new());
        Expect(new ProviderCatalog(path).Harness(first.Root, first.Identity) == global,
            "Clearing an override lost inherited values.");
        File.WriteAllText(path, """{"defaultProvider":null,"providers":{},"harness":{"autoCompact":true,"endpoint":"https://invalid"}}""");
        try
        {
            _ = new ProviderCatalog(path);
            throw new InvalidOperationException("Unknown settings were lost silently.");
        }
        catch (JsonException) { }
    }

    internal static async Task HarnessAdmission(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = files.Settings;
        var options = await ConfigureAsync(path, token, "--root", files.First);
        var root = options.Workspaces.Find("local")!;
        var catalog = options.Providers;
        var sample = string.Concat(Enumerable.Repeat(" alpha", 420));
        var dir = Directory.CreateDirectory(Path.Combine(files.First, ".agents", "skills", "sample"));
        File.WriteAllText(Path.Combine(dir.FullName, "SKILL.md"), "---\nname: sample\ndescription: SAMPLE-TASK\n---\n" + sample);
        File.WriteAllText(Path.Combine(files.First, "AGENTS.md"), sample + " END-RULE");
        File.WriteAllText(Path.Combine(files.First, "guide.txt"), sample);
        var current = catalog.Harness(root.Root, root.Identity);
        var initial = new HarnessOverrides(InstructionTokens: 64, OmitSkillDescriptions: true,
            RepeatLimit: 1, ToolItemTokens: 64, PriorityToolTokens: 128);
        catalog.SetHarness(current, project: initial);
        var lookup = """{"path":"guide.txt"}""";
        var service = new ResponseFixture(ToolStream("first", "read_file", lookup),
            ToolStream("again", "read_file", lookup), Answer("Stopped."), ToolStream("doc", "read_skill", """{"name":"sample"}"""),
            Answer("Finished."))
        {
            BeforeResponse = (index, _) =>
            {
                if (index == 0)
                {
                    var changed = initial with { InstructionTokens = 2048, RepeatLimit = 4, OmitSkillDescriptions = false };
                    catalog.SetHarness(catalog.Harness(root.Root, root.Identity), project: changed);
                }
                return Task.CompletedTask;
            }
        };
        await using var desk = Open(options, service, token);
        var choice = catalog.Choices().Single();
        var id = await desk.StartAsync(new("Inspect", "local", choice, false, null, null, false));
        await FinishedAsync(desk, id, token);
        var turn = desk.Read(id, 1).Single();
        Expect(turn.Result is { Status: TurnStatus.Completed, Evidence: { Stalled: true, RepeatLimit: 1 } } &&
            service.Requests.Count == 3 && !service.Requests[2].TryGetProperty("tools", out _) &&
            service.Requests.All(r => !r.GetRawText().Contains("SAMPLE-TASK", StringComparison.Ordinal) &&
                !r.GetRawText().Contains("END-RULE", StringComparison.Ordinal)), "Policy drift during execution.");
        Expect(service.Requests[0].GetProperty("input").GetRawText().Contains("sample (project)", StringComparison.Ordinal) &&
            !service.Requests[2].GetProperty("instructions").GetString()!.Contains("read_skill", StringComparison.Ordinal),
            "Hidden descriptions lost the skill name, or the final request still prompted a skill lookup.");
        var ordinary = JsonElement.Parse(LastOutput(service.Requests[1].GetProperty("input")));
        Expect(ordinary.GetProperty("contextTruncated").GetBoolean(), "Item limit was ignored.");

        await desk.StartAsync(new("Read the skill", "local", choice, false, id, turn.TurnId, false));
        await FinishedAsync(desk, id, token);
        var body = service.Requests[3].GetRawText();
        var priority = JsonElement.Parse(LastOutput(service.Requests[4].GetProperty("input")));
        Expect(priority.GetProperty("contextTruncated").GetBoolean() &&
            priority.GetProperty("data").GetProperty("content").GetString()!.Length >
                ordinary.GetProperty("data").GetProperty("content").GetString()!.Length &&
            body.Contains("SAMPLE-TASK", StringComparison.Ordinal) && body.Contains("END-RULE", StringComparison.Ordinal),
            "Priority budget, skill description or refreshed project rules missing.");
        var second = desk.Read(id, 2)[1];
        Expect(second.Result.Evidence is { RepeatLimit: 4 } &&
            turn.Settings.Single(s => s.Name == "repeatLimit").Value == "1", "Saved policy changed retroactively.");
        var cli = new ResponseFixture(Answer("OK"));
        using var http = new HttpClient(cli);
        using var trace = new StringWriter();
        var code = await new AskCommand(http).RunAsync(["ask", "--settings", path, "--root", files.First, "Inspect"],
            TextWriter.Null, trace, token);
        var cliTurn = options.Home.Store.Latest().Single(t => t.ConversationId != id);
        Expect(code == 0 && trace.ToString().Contains("repeatLimit=4 (project)", StringComparison.Ordinal) &&
            cliTurn.Settings.Where(s => s.Name != "model").SequenceEqual(second.Settings.Where(s => s.Name != "model")) &&
            cliTurn.Settings.Single(s => s.Name == "model").Source == "default" &&
            second.Settings.Single(s => s.Name == "model").Source == "turn", "CLI and Web disagreed about the same directory.");
    }

    internal static async Task CompactionSettings()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var binding = new WorkspaceBinding("sample", "main", null, null, "local", "directory");
        var policy = new HarnessSettings(null, null, new(CompactAtPercent: 20, SummaryTokens: 256,
            CompactPrompt: Preference, FactChars: 512, RecentExchangeChars: 0), new()).Preview(null);
        Expect(!ContextCheckpoint.Due(819, 4096, policy) && ContextCheckpoint.Due(820, 4096, policy),
            "Threshold rounding ignored the active percentage.");
        foreach (var mode in new[] { "auto", "disabled", "manual", "overflow" })
        {
            Guid id;
            using (var prior = store.Begin(binding, "Initial question"))
            {
                id = prior.Snapshot.ConversationId;
                Expect(prior.Steer(prior.Snapshot.TurnId, new string('z', 768) + "RECENT"), "Could not seed correction.");
                var seed = new RecordingModel([new TextDelta(string.Concat(Enumerable.Repeat(" alpha", 550))), new ResponseCompleted()]);
                await new AgentLoop(seed, []).RunAsync(prior);
            }
            var prompt = mode == "manual" ? "/compact" : mode == "overflow" ? new string('王', 10000) : "Continue";
            using var turn = store.Begin(binding, prompt, resume: id, policy: policy with { AutoCompact = mode == "auto" });
            var service = new ResponseFixture(Answer("Checkpoint"), Answer("Done"));
            using var http = new HttpClient(service);
            var client = Client(http, maxInputTokens: 4096, maxOutputTokens: 1024);
            var result = await new AgentLoop(client, [], record: true).RunAsync(turn);
            if (mode == "overflow")
            {
                Expect(service.Requests.Count == 0 && result.Status == TurnStatus.InvalidResponse, "Overflow forced disabled compression.");
                continue;
            }
            var first = service.Requests[0];
            var compact = mode != "disabled";
            Expect(result.Status == TurnStatus.Completed && service.Requests.Count == (mode == "auto" ? 2 : 1) &&
                first.GetRawText().Contains(Preference, StringComparison.Ordinal) == compact &&
                first.GetProperty("max_output_tokens").GetInt32() == (compact ? 256 : 1024) &&
                !JsonSerializer.Serialize(store.Recent(id).First()).Contains(Preference, StringComparison.Ordinal),
                $"Unexpected summary or leaked prompt: {mode}, {result.Status}, calls {service.Requests.Count}, " +
                $"input {result.Diagnostics!.Requests[0].Input?.EstimatedTokens}, output limit {first.GetProperty("max_output_tokens")}.");
            if (compact)
            {
                var checkpoint = result.Steps[0].Compaction!;
                Expect(checkpoint.Facts.Length <= 512 && checkpoint.Facts.TrimEnd().EndsWith("RECENT", StringComparison.Ordinal) &&
                    checkpoint.RecentExchange.Length == 0 &&
                    service.Requests.Skip(1).All(r => !r.GetRawText().Contains(Preference, StringComparison.Ordinal)),
                    "Recent exchange or fact limit ignored.");
            }
        }
    }

    internal static async Task ExpandedHistory()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var binding = new WorkspaceBinding("sample", "main", null, null, "local", "directory");
        var policy = new HarnessPolicy(RecentExchangeChars: 8192, FactChars: 8192);
        Guid id;
        using (var prior = store.Begin(binding, "Keep the latest facts.", policy: policy))
        {
            id = prior.Snapshot.ConversationId;
            for (var i = 0; i < 7; i++)
                Expect(prior.Steer(prior.Snapshot.TurnId, new string('c', 960) + $"fact-{i}"), "Cannot seed facts.");
            var seed = new RecordingModel([new TextDelta(new string('a', 7100)), new ResponseCompleted()]);
            await new AgentLoop(seed, []).RunAsync(prior);
        }
        using (var summary = store.Begin(binding, "/compact", resume: id, policy: policy))
        {
            using var http = new HttpClient(new ResponseFixture(Answer("Summary.")));
            var client = Client(http);
            var result = await new AgentLoop(client, []).RunAsync(summary);
            Expect(result.Steps[0].Compaction!.RecentExchange.Length > 7000, "Expanded recent exchange ignored.");
        }
        using var next = store.Begin(binding, "Resume.", resume: id, policy: policy);
        var model = new RecordingModel([new TextDelta("OK"), new ResponseCompleted()]);
        await new AgentLoop(model, []).RunAsync(next);
        var recent = model.Requests.Single().Context.Facts;
        Expect(recent.Length <= policy.FactChars && recent.Contains("fact-6", StringComparison.Ordinal),
            "Optional recent text displaced the newest correction in a compacted turn.");
    }
}
