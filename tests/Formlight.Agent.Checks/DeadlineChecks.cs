using System.Runtime.CompilerServices;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;

namespace Formlight.Agent.Checks;

internal static class DeadlineChecks
{
    internal static async Task ProviderTimeout(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        Directory.CreateDirectory(files.Second);
        var path = files.Settings;
        var options = await ConfigureAsync(path, token, "--root", files.First);
        var original = options.Providers.Choices().Single();
        options.Providers.SetLimits(original, original.MaxInputTokens, original.MaxOutputTokens, new(30, 20, 1),
            original.MaxRequests, original.MaxEditRequests);
        var configured = options.Providers.Choices().Single();
        static ResponseFixture Stall()
        {
            return new ResponseFixture("unreachable") { BeforeResponse = (_, token) => Task.Delay(Timeout.Infinite, token) };
        }
        var web = Stall();
        await using var desk = Open(options, web, token);
        var id = await desk.StartAsync(new("ask", "local", configured, false, null, null, false));
        var turn = desk.Current(id)!.Turn;
        Expect(desk.Queue(id, turn.TurnId, "wait"), "Could not queue during a model request.");
        var cli = Stall();
        using var http = new HttpClient(cli);
        using var error = new StringWriter();
        var code = await new AskCommand(http).RunAsync(["ask", "--settings", path, "--root", files.Second, "ask"],
            TextWriter.Null, error, token);
        await FinishedAsync(desk, id, token);
        Expect(code == 1 && error.ToString().Contains("StreamIdle (1s)", StringComparison.Ordinal) &&
            web.Requests.Count == 1 && cli.Requests.Count == 1 && desk.Read(id, 2) is
            [{ Result.StopReason: StopReason.StreamIdle, Result.TimeoutSeconds: 1, FollowUps: [{ Text: "wait" }] }],
            "Web and CLI did not enforce the same idle budget, or replayed after a stall.");
    }

    internal static async Task Deadlines(CancellationToken token)
    {
        await CheckAsync(token, new(), null);
        await CheckAsync(token, new(200, 500, 100), StopReason.TurnTimeout);
        await CheckAsync(token, new(500, 200, 100), StopReason.RequestTimeout);
        await CheckAsync(token, new(500, 500, 100), StopReason.StreamIdle);
        await CheckAsync(token, new(), StopReason.HostShutdown);
        await CheckAsync(token, new(), StopReason.User);
        await CheckAsync(token, new(), StopReason.TransportTimeout);
        await CheckAsync(token, new(120, 115, 100), StopReason.StreamIdle);
        await InspectionDeadlineAsync(shutdown: true);
        await InspectionDeadlineAsync(shutdown: false);

        // A temporary question has no durable turn lock. A later user stop must not hide its timeout.
        using var stop = new CancellationTokenSource();
        var clock = new ManualClock();
        var model = new RecordingModel
        {
            Respond = _ =>
            {
                clock.Advance(31);
                stop.Cancel();
                return [new ResponseCompleted()];
            }
        };
        var aside = new AgentLoop(model, [], 1, new(30), clock) { Aside = true };
        var result = await aside.RunAsync("Check.", stop.Token);
        Expect(result is { Status: TurnStatus.Cancelled, StopReason: StopReason.TurnTimeout, TimeoutSeconds: 30 },
            $"Lost the first stop reason during cleanup: {result.StopReason}.");
    }

    private static async Task InspectionDeadlineAsync(bool shutdown)
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        using var stop = new CancellationTokenSource();
        using var turn = store.Begin(new("sample", "main", null, null, "test"), "Inspect.");
        var clock = new ManualClock();
        var model = new RecordingModel([new TextDelta("Done"), new ResponseCompleted()]);
        var loop = new AgentLoop(model, [], limits: new(30), clock: clock)
        {
            InspectChangesAsync = (_, token) =>
            {
                if (shutdown)
                    stop.Cancel();
                else
                    clock.Advance(31);
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Git inspection ignored host cancellation or the turn deadline.");
            }
        };
        Expect(turn.Queue(turn.Snapshot.TurnId, "pending"), "Missing queue before inspection.");
        await loop.RunAsync(turn, stop.Token, StopReason.HostShutdown);
        Expect(store.Latest().Single() is
        {
            Answer: "Done", Result.StopReason: null, Result.Changes.Warning: not null,
            FollowUps: [{ Text: "pending" }]
        }, "An expired optional inspection replaced the answer or dropped the queue.");
    }

    private static async Task CheckAsync(CancellationToken token, TimeLimits limits, StopReason? expected)
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var turn = store.Begin(new("sample", "main", null, null, "test"), "Inspect.");
        var clock = new ManualClock();
        var model = new Stream(clock, stop, expected);
        var reader = new RecordingReader();
        var loop = new AgentLoop(model, [reader], 2, limits, clock);
        var current = turn.Snapshot.TurnId;
        Expect(turn.Queue(current, "pending"), "Missing follow-up.");
        var result = await loop.RunAsync(turn, stop.Token, expected == StopReason.HostShutdown ? StopReason.HostShutdown : StopReason.User);
        var record = store.Latest().Single();
        Expect(record.Result.StopReason == expected && result.StopReason == expected &&
            record.FollowUps is [{ Text: "pending" }] && reader.Started.SequenceEqual(["first"]),
            $"Unexpected deadline, queue or dispatch for {expected}: {result}.");
        if (expected is null)
        {
            Expect(result.Status == TurnStatus.Completed && result.Steps.Length == 2 &&
                result.Steps[1].Text == "part one part two", "Progressing stream stopped after three minutes.");
            return;
        }
        var cancelled = expected is StopReason.HostShutdown or StopReason.User or StopReason.TurnTimeout;
        Expect(result.Status == (cancelled ? TurnStatus.Cancelled : TurnStatus.Interrupted) &&
            record.Result.Steps.Length == 1 && record.Result.Partial?.Text.StartsWith("part one", StringComparison.Ordinal) == true,
            $"Lost partial or verified evidence for {expected}.");
    }

    private sealed class Stream(ManualClock clock, CancellationTokenSource stop, StopReason? scenario) : IModelClient
    {
        public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (request.Number == 1)
            {
                foreach (var item in Call("read", """{"path":"first"}"""))
                    yield return item;
                yield return new ResponseCompleted();
                yield break;
            }

            yield return new TextDelta("part one");
            clock.Advance(70);
            if (scenario == StopReason.StreamIdle)
            {
                yield return new TextDelta("");
                clock.Advance(40);
                // A late request and turn deadline during stream disposal must not replace the first cause.
                clock.Advance(15);
            }
            else
            {
                yield return new ReasoningProgress();
                clock.Advance(70);
                yield return new TextDelta(" part two");
                if (scenario == StopReason.TransportTimeout)
                    throw new TimeoutException("Transport timed out.");
                if (scenario is StopReason.User or StopReason.HostShutdown)
                {
                    yield return new CallStarted("incomplete", "read_file");
                    yield return new ArgumentsDelta("incomplete", "{");
                    stop.Cancel();
                }
                clock.Advance(70);
            }
            if (scenario is not null)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            yield return new ResponseCompleted();
        }
    }
}
