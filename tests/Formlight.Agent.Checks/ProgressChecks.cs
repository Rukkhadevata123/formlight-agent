using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ProgressChecks
{
    internal static async Task RepeatedReads()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        var store = new ConversationStore(files.History);
        foreach (var correct in new[] { false, true })
        {
            using var turn = store.Begin(session.Target, "Inspect guide.txt");
            var id = turn.Snapshot.TurnId;
            var clock = new DeadlineChecks.ManualClock();
            var index = 0;
            var fixture = new ResponseFixture
            {
                Respond = request =>
                {
                    var prompt = request.GetProperty("instructions").GetString()!;
                    switch (++index)
                    {
                        case 1:
                            clock.Advance(25);
                            break;
                        case 2:
                            Expect(prompt.Contains("20s left", StringComparison.Ordinal) &&
                                prompt.Contains("Finish soon", StringComparison.Ordinal), "Lost the turn clock.");
                            return ToolStream("other-id", "read_file", """{"start_line": 1, "path": "guide.txt"}""");
                        case 3:
                            Expect(prompt.Contains("Change strategy", StringComparison.Ordinal), "No repetition warning.");
                            break;
                        case 4 when correct:
                            Expect(turn.CanSteer && request.GetProperty("tools").GetArrayLength() > 0 &&
                                !prompt.Contains("Change strategy", StringComparison.Ordinal) &&
                                request.GetProperty("input").GetRawText().Contains("Read notes", StringComparison.Ordinal),
                                "A correction should restore tool use.");
                            return ToolStream("notes", "read_file", """{"path":"notes.txt"}""");
                        case 4:
                            Expect(!turn.CanSteer && !request.TryGetProperty("tools", out _) &&
                                prompt.Contains("repeated tool results", StringComparison.Ordinal) &&
                                turn.Queue(id, "later"), "A stalled turn must seal and allow follow-ups.");
                            return Answer("No further evidence.");
                        case 5 when correct:
                            return Answer("Found notes.");
                        case > 4:
                            throw new InvalidOperationException("Unexpected request after repeated calls.");
                    }
                    return ToolStream($"read{index}", "read_file", """{"path":"guide.txt"}""");
                }
            };
            using var http = new HttpClient(fixture);
            var model = new ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "test");
            var loop = new AgentLoop(model, WorkspaceTools.Create(session), 8, new(45), clock);
            loop.Progress += (number, _) =>
            {
                if (correct && number == 3 && turn.Snapshot.Result.Steps is
                    [_, _, { Exchanges: [{ Result.Status: ToolStatus.Completed }] }])
                {
                    Expect(turn.Steer(id, "Read notes"), "Correction arrived too late.");
                }
            };
            var result = await loop.RunAsync(turn);
            Expect(result.Status == TurnStatus.Completed && result.RequestNumber == (correct ? 5 : 4) &&
                result.Evidence?.Stalled == !correct, "Unexpected stop after repeated reads.");
            foreach (var (n, body) in fixture.Requests.Index())
            {
                var input = result.Diagnostics!.Requests[n].Input!;
                var remaining = input.InputLimit - input.EstimatedTokens;
                var prompt = body.GetProperty("instructions").GetString()!;
                var spare = int.Parse(prompt.Split("Estimated spare input: ~")[1].Split(' ')[0]);
                Expect(spare <= remaining && remaining - spare < 64 &&
                    prompt.Contains($"{(n == 3 && !correct ? 0 : 7 - n)} tool batches", StringComparison.Ordinal),
                    "Wrong request or token headroom.");
            }
        }
    }

    internal static async Task FailedChecksAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(token));
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var call = 0;
        var fixture = new ResponseFixture
        {
            Respond = body =>
            {
                if (!body.TryGetProperty("tools", out _))
                {
                    Expect(body.GetProperty("instructions").GetString()!.Contains("1 failed", StringComparison.Ordinal),
                        "Successful inspection hid a failed check.");
                    return Answer("Cannot complete.");
                }
                return ++call switch
                {
                    2 => ToolStream("inspect", "bash", """{"command":"ls"}"""),
                    > 4 => throw new InvalidOperationException("Did not stop a failing check."),
                    _ => ToolStream($"check{call}", "bash", """{"command":"echo diagnostic $$ >&2; exit 17","verify":true}""")
                };
            }
        };
        using var http = new HttpClient(fixture);
        var client = new ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "test");
        using var turn = new ConversationStore(files.History).Begin(session.Target, "Run the check.", editing: true);
        var result = await new AgentLoop(client, WorkspaceTools.Create(session, true), 12).RunAsync(turn, token);
        Expect(result is { RequestNumber: 5, Status: TurnStatus.Completed, Evidence: { Stalled: true, Failed: 1, Passed: 0 } } &&
            result.Steps.SelectMany(s => s.Exchanges).All(e => e.Result.Status == ToolStatus.Completed) &&
            turn.Snapshot.Result.Evidence == result.Evidence, "Failed commands were lost or repeated beyond the stop.");
        Console.WriteLine("PASS nonzero verification survives successful lookup, repeated failures force an early summary");
    }
}
