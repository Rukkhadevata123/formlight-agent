using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using static Formlight.Agent.Checks.DeskFixture;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

// Replay the same task with different cutoffs. Judge the files and tool receipts, not the model's answer.
internal static class BudgetEvaluation
{
    private const string Patch = "*** Begin Patch\n*** Update File: status.txt\n@@\n-pending\n+ready\n*** End Patch";
    private const string Verify = """{"command":"grep -qx ready status.txt","verify":true}""";

    internal static async Task RunAsync(CancellationToken token)
    {
        Console.WriteLine("Edit budget | requests | written | verified | input/output | elapsed ms");
        foreach (var limit in new[] { 2, 3, 4, 6, 8, 12, 24, 32 })
            await RunCaseAsync(limit, token);
        Console.WriteLine("Review budget | requests | evidence | missing | attempts per item | estimated inputs | elapsed ms");
        foreach (var limit in new[] { 6, 24, 32 })
            await ReviewAsync(limit, token);
        await CheckWebBudgetsAsync(token);
        await EditingChecks.RepairAsync(token);
        await ProgressChecks.FailedChecksAsync(token);
    }

    // One valid excerpt per request, with one correctable range error after the first excerpt.
    // Measure the actual SDK inputs and observed reads, not the scripted provider's dummy usage.
    private static async Task ReviewAsync(int limit, CancellationToken token)
    {
        const int required = 18;
        var read = new List<int>();
        var reader = WorkspaceTools.ReadFile((_, line, _, _) =>
        {
            read.Add(line);
            return Task.FromResult(new ToolResult(ToolStatus.Completed, $"Finding {line}: check failed."));
        });
        var attempts = 0;
        var fixture = new ResponseFixture
        {
            Respond = request =>
            {
                if (!request.TryGetProperty("tools", out _) || read.Count == required)
                    return Answer("Report.");
                var line = ++attempts == 2 ? 0 : read.Count + 1;
                return ToolStream($"read-{attempts}", "read_file", JsonSerializer.Serialize(new { path = "review.txt", start_line = line }));
            }
        };
        using var http = new HttpClient(fixture);
        var model = new ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "fixture");
        var result = await new AgentLoop(model, [reader], limit).RunAsync("Review all findings.", token);
        var expected = Math.Min(required, limit - 2);
        var diagnostics = result.Diagnostics!;
        var estimate = diagnostics.Requests.Sum(request => request.Input!.EstimatedTokens);
        Console.WriteLine($"{limit,13} | {result.RequestNumber,8} | {read.Count,8} | {required - read.Count,7} | " +
            $"{(double)attempts / read.Count,17:F2} | {estimate,16} | {diagnostics.DurationMs}");
        Expect(result.Status == TurnStatus.Completed && result.RequestNumber == expected + 2 &&
            result.Steps[1].Exchanges.Single().Result.Status == ToolStatus.InvalidArguments &&
            read.SequenceEqual(Enumerable.Range(1, expected)), "Review lost or repeated an excerpt.");
    }

    private static async Task RunCaseAsync(int limit, CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.First, "status.txt");
        var settings = Path.Combine(files.Home, "settings.json");
        File.WriteAllText(path, "pending\n");
        File.WriteAllText(Path.Combine(files.Home, "key"), "dummy-fixture");
        File.WriteAllText(settings, ProfileJson(new
        {
            protocol = "responses",
            endpoint = "https://provider.invalid/api",
            model = "fixture",
            apiKeyFile = "key",
            maxRequests = 5,
            maxEditRequests = limit
        }));

        var step = 0;
        var fixture = new ResponseFixture
        {
            Respond = request =>
            {
                if (!request.TryGetProperty("tools", out var tools) || tools.GetArrayLength() == 0)
                {
                    Expect(step == limit - 1, "The summary was reserved at the wrong request.");
                    return Answer("End of budget.");
                }
                return ++step switch
                {
                    1 => ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch = Patch })),
                    2 => CommitPreview(request.GetProperty("input")),
                    3 => ToolStream("verify", "bash", Verify),
                    _ => Answer("Done.")
                };
            }
        };
        using var http = new HttpClient(fixture);
        using var trace = new StringWriter();
        var exit = await new AskCommand(http).RunAsync(
            ["edit", "--settings", settings, "--root", files.First, "Change pending to ready in status.txt and verify."],
            TextWriter.Null, trace, token);
        Expect(exit == 0, $"Budget {limit} failed: {trace}");
        var turn = new ConversationStore(Path.Combine(files.Home, "conversations")).Latest().Single().Result;
        var calls = turn.Steps.SelectMany(s => s.Exchanges).ToArray();
        var content = File.ReadAllText(path);
        var written = content == "ready\n";
        var verified = written && calls is [.., { Call.Name: "bash" } check] &&
            JsonElement.Parse(check.Result.Content).GetProperty("data").GetProperty("exitCode").GetInt32() == 0;
        var usage = turn.TotalUsage();
        Console.WriteLine($"{limit,11} | {fixture.Requests.Count,8} | {written,7} | {verified,8} | " +
            $"{usage?.Input}/{usage?.Output} | {turn.Diagnostics?.DurationMs}");
        Expect(turn.Diagnostics?.Limit == limit && fixture.Requests.Count == Math.Min(4, limit) &&
            calls is [{ Call.Name: "apply_patch" }, ..] &&
            calls.Length == fixture.Requests.Count - 1 && calls.All(c => c.Result.Status == ToolStatus.Completed) &&
            content == (limit >= 3 ? "ready\n" : "pending\n") && verified == (limit >= 4),
            $"Budget {limit} did not preserve preview, commit and verification boundaries.");
        var guidance = Guidance(fixture.Requests[^1]);
        var expected = limit switch
        {
            2 => "preview only",
            3 => "no verification",
            _ => "1 passed"
        };
        Expect(guidance.Contains(expected, StringComparison.OrdinalIgnoreCase) &&
            trace.ToString().Contains(expected, StringComparison.OrdinalIgnoreCase),
            $"Missing {expected} in the request or CLI evidence for budget {limit}.");
    }

    private static async Task CheckWebBudgetsAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        File.WriteAllLines(Path.Combine(files.First, "guide.txt"), Enumerable.Range(1, 8).Select(n => $"step {n}"));
        var options = await ConfigureAsync(Path.Combine(files.Home, "settings.json"), token, "--root", files.First);
        var catalog = options.Providers;
        var initial = catalog.Choices().Single();
        catalog.SetLimits(initial, initial.MaxInputTokens, initial.MaxOutputTokens, initial.Timeouts, 3, 9);
        var first = catalog.Choices().Single();
        var line = 0;
        var web = new ResponseFixture
        {
            BeforeResponse = (index, _) =>
            {
                if (index == 0)
                    catalog.SetLimits(first, first.MaxInputTokens, first.MaxOutputTokens, first.Timeouts, 4, 12);
                return Task.CompletedTask;
            },
            Respond = body =>
            {
                if (!body.TryGetProperty("tools", out var tools) || tools.GetArrayLength() == 0)
                    return Answer("Done.");
                line++;
                return ToolStream($"line{line}", "read_file",
                    JsonSerializer.Serialize(new { path = "guide.txt", start_line = line, end_line = line }));
            }
        };
        await using var desk = Open(options, web);
        foreach (var (editing, expected) in new[] { (true, 9), (false, 4) })
        {
            line = 0;
            var id = await desk.StartAsync(new("Inspect", "local", catalog.Choices().Single(), editing, null, null, false));
            await FinishedAsync(desk, id, token);
            var result = desk.Read(id, 1).Single().Result;
            Expect(result.Status == TurnStatus.Completed && result.Diagnostics?.Limit == expected &&
                result.RequestNumber == expected && line == expected - 1 &&
                result.Steps.SelectMany(s => s.Exchanges).All(e => e.Result.Status == ToolStatus.Completed),
                $"Web expected {expected} requests, got {result.RequestNumber}/{result.Diagnostics?.Limit} " +
                $"with {line} reads and {result.Status}: {result.Error}");
        }
        Console.WriteLine("PASS Web edit finished at 9 requests despite a live settings change, next ask used 4");
    }
}
