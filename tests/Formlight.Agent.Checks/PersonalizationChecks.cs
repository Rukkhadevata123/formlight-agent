using System.Runtime.CompilerServices;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class PersonalizationChecks
{
    internal static async Task ScopedRulesAndCommands(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var root = files.First;
        File.WriteAllText(Path.Combine(files.Home, "AGENTS.md"), "GLOBAL-RULE");
        File.WriteAllText(Path.Combine(root, "AGENTS.md"), "PROJECT-RULE");
        foreach (var (dir, rule) in new[] { ("src", "SRC-RULE"), ("src/deep", "DEEP-RULE"), ("tests", "TEST-RULE"), ("other", "UNRELATED-RULE") })
        {
            Directory.CreateDirectory(Path.Combine(root, dir));
            File.WriteAllText(Path.Combine(root, dir, "AGENTS.md"), rule);
        }
        var global = Directory.CreateDirectory(Path.Combine(files.Home, "skills", "inspect")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, ".agents", "skills", "inspect")).FullName;
        const string header = "---\nname: inspect\ndescription: inspect sources\n---\n";
        File.WriteAllText(Path.Combine(global, "SKILL.md"), header + "SHADOWED-BODY");
        File.WriteAllText(Path.Combine(project, "SKILL.md"), header + "MANUAL-PROJECT-BODY");
        Directory.CreateDirectory(Path.Combine(project, "references"));
        File.WriteAllText(Path.Combine(project, "references", "guide.md"), "MANUAL-REFERENCE");
        var sharedCommands = Directory.CreateDirectory(Path.Combine(files.Home, "commands")).FullName;
        var localCommands = Directory.CreateDirectory(Path.Combine(root, ".agents", "commands")).FullName;
        File.WriteAllText(Path.Combine(sharedCommands, "explain.md"), "GLOBAL-COMMAND $1");
        File.WriteAllText(Path.Combine(localCommands, "explain.md"), "Explain $1; arguments: $ARGUMENTS");
        File.WriteAllText(Path.Combine(sharedCommands, "global.md"), "Global $1");
        File.WriteAllText(Path.Combine(localCommands, "btw.md"), "FORBIDDEN");
        File.WriteAllText(Path.Combine(localCommands, "two.md"), "Need $2");
        var fixture = new ResponseFixture(ToolStream("ref", "read_skill", """{"name":"inspect","file":"references/guide.md"}"""), Answer("Checked."));
        using var http = new HttpClient(fixture);
        var cli = new AskCommand(http);
        var (status, _, trace) = await Run(cli, files, token, "ask", "--rule-path", "src/deep/file.cs", "--rule-path", "tests/test.cs",
            "--skill", "inspect", "Compare two scopes.");
        Expect(status == 0, trace);
        var first = fixture.Requests[0].GetRawText();
        Expect(new[] { "GLOBAL-RULE", "PROJECT-RULE", "SRC-RULE", "DEEP-RULE", "TEST-RULE", "MANUAL-PROJECT-BODY" }
            .All(t => first.Contains(t, StringComparison.Ordinal)) &&
            !first.Contains("UNRELATED-RULE", StringComparison.Ordinal) && !first.Contains("SHADOWED-BODY", StringComparison.Ordinal) &&
            first.Contains("project/src/deep/AGENTS.md (scope: src/deep/)", StringComparison.Ordinal) &&
            first.IndexOf("SRC-RULE", StringComparison.Ordinal) < first.IndexOf("DEEP-RULE", StringComparison.Ordinal),
            "Directory rules or manually selected project skill were scoped incorrectly.");
        Expect(fixture.Requests[1].GetRawText().Contains("MANUAL-REFERENCE", StringComparison.Ordinal), "Manually opened skill could not read its references.");
        var command = await Run(cli, files, token, "ask", "--preview-command", "/explain \"src/my file.cs\" second");
        Expect(command.Status == 0 && command.Answer.Trim() == "Explain src/my file.cs; arguments: src/my file.cs second" &&
            command.Trace.Contains("project/.agents/commands/explain.md", StringComparison.Ordinal), "Quoted template parameters were not preserved.");
        var fallback = await Run(cli, files, token, "ask", "--preview-command", "/global \"src/my file.cs\"");
        Expect(fallback.Status == 0 && fallback.Answer.Trim() == "Global src/my file.cs", "Global command not used.");
        foreach (var invalid in new[] { "/explain", "/explain \"unclosed", "/two one", "/btw should not send", "/compact", "/../explain one" })
        {
            var rejected = await Run(cli, files, token, "ask", "--preview-command", invalid);
            Expect(rejected.Status != 0, $"Accepted invalid command preview: {invalid}");
        }
        Expect(fixture.Requests.Count == 2 && options.Home.Store.Latest().Count() == 1, "Command preview contacted the model or created history.");
    }

    internal static async Task RoleRouting(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await new Integration.GitChecks(token).SeedAsync(files.First);
        File.AppendAllText(Path.Combine(files.First, "Bounds.cs"), "\n// changed\n");
        var options = await ConfigureLocalAsync(files, token);
        var catalog = options.Providers;
        catalog.Save("secondary", "https://secondary.invalid/api", "second", "second-credential", false, true);
        var primary = catalog.Choices().Single(p => p.Id == "fixture");
        var secondary = catalog.Choices().Single(p => p.Id == "secondary");
        catalog.ConfigureModel(secondary, secondary.Model, "low,high", "low");
        secondary = catalog.Choices().Single(p => p.Id == "secondary");
        catalog.SetLimits(secondary, 8192, 1024, secondary.Timeouts, 8, null);
        secondary = catalog.Choices().Single(p => p.Id == "secondary");
        catalog.SetRole("ordinary", null, new(primary.Id, primary.Model));
        catalog.SetRole("plan", null, new(secondary.Id, secondary.Model, Effort: "high"));
        catalog.SetRole("review", null, new(secondary.Id, secondary.Model, Effort: "low"));
        CheckContinuationRoutes(catalog, primary, secondary);
        var main = new ResponseFixture(Answer("Initial private-state-free prose."), Answer("Explicit model."), Answer("After checkpoint."));
        var alternate = new ResponseFixture(Answer("Planning only."), Answer("""{"findings":[],"limitations":"static review"}"""),
            Answer("Summary on secondary."), Answer("Consented new provider."))
        {
            Endpoint = new("https://secondary.invalid/api/responses"),
            Credential = "second-credential"
        };
        using var routing = new Router(main, alternate);
        using var http = new HttpClient(routing, disposeHandler: false);
        var cli = new AskCommand(http);
        var first = await Run(cli, files, token, "ask", "Ordinary task.");
        Expect(first.Status == 0, first.Trace);
        var origin = options.Home.Store.Latest().Single();
        Expect(origin.Settings.Single(s => s.Name == "model").Source == "role:ordinary", "Ordinary role not recorded.");
        await using var desk = Open(options, routing, token);
        {
            var id = await desk.StartAsync(new("Plan only", "local", primary, false, null, null, false, Planning: true, UseRole: true));
            await FinishedAsync(desk, id, token);
            var saved = options.Home.Store.Recent(id).First();
            Expect(saved.Model == secondary.Label && saved.ReasoningEffort == "high" &&
                saved.Settings.Single(s => s.Name == "reasoningEffort").Source == "role:plan" &&
                !alternate.Requests[0].GetProperty("tools").EnumerateArray().Any(t => t.GetProperty("name").ValueEquals("bash")),
                "Plan role changed permissions or lost its effort.");
        }
        var review = await Run(cli, files, token, "review", "Inspect the change.");
        Expect(review.Status == 0, review.Trace);
        Integration.GitChecks.ExpectReviewTools(alternate.Requests[1]);
        Expect(alternate.Requests[1].GetProperty("reasoning").GetProperty("effort").ValueEquals("low"), "Review effort did not reach the second endpoint.");
        var explicitChoice = await Run(cli, files, token, "plan", "--provider", primary.Id, "Override role.");
        Expect(explicitChoice.Status == 0 && main.Requests.Count == 2, explicitChoice.Trace);
        catalog.SetRole("summary", null, new(secondary.Id, secondary.Model, Effort: "low"));
        var refused = await Run(cli, files, token, "ask", "--resume", origin.ConversationId.ToString(), "/compact");
        Expect(refused.Status != 0 && main.Requests.Count == 2 && alternate.Requests.Count == 2, "Unconfirmed history reached the summary provider.");
        var summary = await Run(cli, files, token, "ask", "--resume", origin.ConversationId.ToString(), "--allow-history-transfer", "/compact");
        Expect(summary.Status == 0, summary.Trace);
        var compacted = options.Home.Store.Recent(origin.ConversationId).First();
        var body = alternate.Requests[2];
        Expect(compacted.Result.Steps is [{ Compaction: not null }] &&
            compacted.Result.Diagnostics?.Requests[0].Input is { InputLimit: 8192, OutputLimit: 1024 } measurement &&
            measurement.ModelLabel == secondary.Label && !body.TryGetProperty("tools", out _) &&
            !body.GetProperty("input").EnumerateArray().Any(i => i.TryGetProperty("type", out var type) && type.ValueEquals("reasoning")) &&
            body.GetRawText().Contains("Initial private-state-free prose.", StringComparison.Ordinal) && main.Requests.Count == 2,
            "Checkpoint did not use the independent text-only model and budget.");
        var resumed = await Run(cli, files, token, "ask", "--resume", origin.ConversationId.ToString(), "--allow-history-transfer", "Continue normally.");
        Expect(resumed.Status == 0 && main.Requests.Count == 3 &&
            main.Requests[2].GetRawText().Contains("Summary on secondary.", StringComparison.Ordinal), resumed.Trace);
        var denied = await Run(cli, files, token, "ask", "--provider", secondary.Id, "--resume", origin.ConversationId.ToString(), "Switch.");
        Expect(denied.Status != 0 && alternate.Requests.Count == 3, "Unconfirmed main provider transfer succeeded.");
        var allowed = await Run(cli, files, token, "ask", "--provider", secondary.Id, "--resume", origin.ConversationId.ToString(),
            "--allow-history-transfer", "Switch.");
        Expect(allowed.Status == 0 && alternate.Requests.Count == 4, allowed.Trace);
        var reopened = new ProviderCatalog(files.Settings);
        Expect(reopened.Role("plan")?.Effort == "high" && reopened.Role("summary")?.Provider == secondary.Id, "Role settings did not persist.");
        await CheckSummaryOutputBudgets(token);
    }

    private static async Task CheckSummaryOutputBudgets(CancellationToken token)
    {
        var cases = new (int MainOutput, int? SummaryOutput, int Preference, int Expected, bool Adjusted)[]
        {
            (256, 2048, 2048, 2048, false),
            (2048, 256, 2048, 256, true),
            (256, 2048, 512, 512, false),
            (256, null, 2048, 256, true)
        };
        foreach (var (mainOutput, summaryOutput, preference, expected, adjusted) in cases)
        {
            using var files = new WorkspaceFixture();
            var options = await ConfigureLocalAsync(files, token);
            var catalog = options.Providers;
            var initial = catalog.Choices().Single();
            catalog.SetLimits(initial, 8192, mainOutput, initial.Timeouts, 8, null);
            catalog.SetHarness(catalog.Harness(), user: new(SummaryTokens: preference));
            if (summaryOutput is { } limit)
            {
                catalog.Save("summary-role", "https://provider.invalid/api", "summary-model", "dummy-fixture",
                    replace: false, allowPrivateFile: true);
                var sum = catalog.Choices().Single(c => c.Id == "summary-role");
                catalog.SetLimits(sum, 8192, limit, sum.Timeouts, 8, null);
                catalog.SetRole("summary", null, new(sum.Id, sum.Model));
            }
            var mainChoice = catalog.Choices().Single(c => c.Id == initial.Id);
            var transport = new ResponseFixture(Answer("Seed."), Answer("Compacted."));
            await using var desk = Open(options, transport, token);
            var id = await desk.StartAsync(new("Start", "local", mainChoice, false, null, null, false, AllowHistoryTransfer: true));
            await FinishedAsync(desk, id, token);
            var origin = options.Home.Store.Recent(id).First();
            Expect(transport.Requests[0].GetProperty("max_output_tokens").GetInt32() == mainOutput,
                $"Ordinary turn output changed unexpectedly for ({mainOutput}, {summaryOutput}, {preference}).");

            await desk.StartAsync(new("/compact", "local", mainChoice, false, id, origin.TurnId, false, AllowHistoryTransfer: true));
            await FinishedAsync(desk, id, token);
            var compacted = options.Home.Store.Recent(id).First();
            var body = transport.Requests[1];
            var expectedModel = summaryOutput.HasValue ? "summary-model" : mainChoice.Model;
            var setting = compacted.Settings.Single(s => s.Name == "summaryTokens");
            Expect(body.GetProperty("model").ValueEquals(expectedModel) &&
                body.GetProperty("max_output_tokens").GetInt32() == expected &&
                setting.Value == expected.ToString() &&
                (setting.Adjustment is not null) == adjusted,
                $"Summary budget mismatch for ({mainOutput}, {summaryOutput?.ToString() ?? "none"}, {preference}): model={body.GetProperty("model")}, wire={body.GetProperty("max_output_tokens")}, setting={setting.Value} ({setting.Adjustment})");
        }
    }

    private static void CheckContinuationRoutes(ProviderCatalog catalog, ProviderChoice primary, ProviderChoice secondary)
    {
        var resume = new TurnRequest(" 继续 ", false, primary, Guid.NewGuid(), Guid.NewGuid(), null)
        {
            PreviousReview = new ReviewTarget(Branch: "main")
        };
        var routes = resume.ResolveRoutes(catalog, explicitModel: false);
        var bound = resume.WithRoutes(routes);
        Expect(bound.Provider == secondary && bound.ModelSource == "role:review" &&
            bound.Effort == "low" && bound.EffortSource == "role:review", "Review continuation lost its role or effort.");

        Expect((resume with { Planning = true }).ResolveRoutes(catalog, false).Primary.Source == "role:plan",
            "Planning inherited a review.");
        Expect((resume with { Editing = true }).ResolveRoutes(catalog, false).Primary.Source == "role:ordinary",
            "Editing inherited a review.");
        Expect((resume with { Prompt = "Continue normally." }).ResolveRoutes(catalog, false).Primary.Source == "role:ordinary",
            "A new question inherited a review.");
        Expect(resume.ResolveRoutes(catalog, explicitModel: true).Primary.Choice == primary,
            "The inherited role overrode an explicit model.");
    }

    internal static async Task RetryClassification(CancellationToken token)
    {
        var clock = new ManualClock();
        var model = new RecordingModel
        {
            Respond = request => request.Number == 1 ? throw new IOException("not sent") : [new TextDelta("Done."), new ResponseCompleted()]
        };
        var loop = new AgentLoop(model, [], 4, new TimeLimits { MaxRateLimitWaitSeconds = 3 }, clock);
        loop.Activity += activity =>
        {
            if (activity.Phase == RequestPhase.RetryWait)
                clock.Advance(1);
        };
        var retry = await loop.RunAsync("Retry known pre-send failure.", token);
        Expect(retry.Status == TurnStatus.Completed && retry.RequestNumber == 2 && retry.Diagnostics?.Retry is { Kind: "before-send", AfterRequest: 1 },
            "Known pre-send failure did not consume a bounded retry.");
        var interrupted = await new AgentLoop(new PartialTransport(), [], 4, new TimeLimits { MaxRateLimitWaitSeconds = 3 })
            .RunAsync("Never retry partial content.", token);
        Expect(interrupted.Status == TurnStatus.Interrupted && interrupted.RequestNumber == 1 &&
            interrupted.Partial?.Text == "incomplete" && interrupted.Diagnostics?.Retry is null,
            "Partial transport failure was retried or lost its draft.");
    }

    private sealed class PartialTransport : IModelClient
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            yield return new RequestSending();
            yield return new TextDelta("incomplete");
            throw new IOException("disconnected");
        }
    }

    private static async Task<(int Status, string Answer, string Trace)> Run(AskCommand cli, WorkspaceFixture files, CancellationToken token,
        string verb, params string[] args)
    {
        using var answer = new StringWriter();
        using var trace = new StringWriter();
        var status = await cli.RunAsync([verb, "--settings", files.Settings, "--root", files.First, .. args], answer, trace, token);
        return (status, answer.ToString(), trace.ToString());
    }

    private sealed class Router(HttpMessageHandler main, HttpMessageHandler alternate) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _main = new(main);
        private readonly HttpMessageInvoker _alternate = new(alternate);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return (request.RequestUri?.Host switch
            {
                "provider.invalid" => _main,
                "secondary.invalid" => _alternate,
                _ => throw new InvalidOperationException("Unexpected endpoint.")
            }).SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _main.Dispose();
                _alternate.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
