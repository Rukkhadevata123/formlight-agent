using System.Globalization;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;

namespace Formlight.Agent.Checks;

internal static class ReplayChecks
{
    private const string Read = "read_file";
    private const string First = """{"path":"first"}""";

    internal static async Task CompleteCall()
    {
        var reader = new RecordingReader();
        var model = new RecordingModel(
            [
                new TextDelta("Reading."),
                new CallStarted("a", Read),
                new ArgumentsDelta("a", """{"path":"first","start_"""),
                new ArgumentsDelta("a", """line":2,"end_line":2}"""),
                new CallCompleted("a"),
                new ResponseCompleted()
            ],
            [new TextDelta("first:2 "), new TextDelta("第二行"), new ResponseCompleted()]);

        var turn = await new AgentLoop(model, [reader]).RunAsync("question");
        Expect(turn.Status == TurnStatus.Completed && turn.Steps.Length == 2, "Missing final step.");
        Expect(reader.Started is ["first"] && model.Requests.Count == 2, "Expected one read and two requests.");
        Expect(model.Requests[0].History.IsEmpty && model.Requests[0].Tools is [{ Name: Read }], "Initial request.");
        var followUp = model.Requests[1];
        Expect(followUp is { Number: 2, Prompt: "question" }, "Wrong follow-up request.");
        var firstStep = followUp.History.Single();
        var exchange = firstStep.Exchanges.Single();
        Expect(firstStep.Text == "Reading." && exchange.Call is { Id: "a", Name: Read }, "Wrong call.");
        Expect(exchange.Result == new ToolResult(ToolStatus.Completed, "第二行"), "Wrong inclusive line range.");
        Expect(turn.Steps[1] is { Text: "first:2 第二行", Exchanges.IsEmpty: true }, "Text fragments lost.");
    }

    internal static async Task InterruptedCall()
    {
        ModelEvent[] stream =
        [
            new CallStarted("a", Read), new ArgumentsDelta("a", """{"path":"""),
            new ArgumentsDelta("a", "\"first\"}"), new CallCompleted("a")
        ];
        foreach (var cut in new[] { 2, 3, 4 })
        {
            var reader = new RecordingReader();
            var model = new RecordingModel(stream[..cut]);
            var turn = await new AgentLoop(model, [reader]).RunAsync("question");
            Expect(turn.Status == TurnStatus.Interrupted && turn.Steps.IsEmpty, $"False completion at event {cut}.");
            Expect(reader.Started.Count == 0 && model.Requests.Count == 1, $"Early dispatch at event {cut}.");
        }
    }

    internal static async Task InvalidBatch()
    {
        ModelEvent[][] invalid =
        [
            Call("first-call", First),
            Call("wrong-type", """{"path":"last","start_line":"1"}"""),
            Call("unknown", First, "unregistered"),
            Call("malformed", "{"),
            Call("unpaired-surrogate", """{"path":"\uDEAD"}"""),
            Call("unpaired-name", """{"\uD800":"first"}"""),
            Call("long-path", $$"""{"path":"{{new string('x', 1025)}}"}"""),
            [new ResponseCompleted(), new TextDelta("late")],
            Call("not-object", "[]"),
            Call("duplicate-field", """{"path":"first","path":"last"}"""),
            Call("missing-path", "{}"),
            Call("absolute-path", """{"path":"/etc/profile"}"""),
            Call("drive-path", """{"path":"C:/data/file"}"""),
            Call("escape", """{"path":"dir/../../file"}"""),
            Call("retarget", """{"path":"first","project_id":"beta"}"""),
            Call("extra-field", """{"path":"first","unused":0}"""),
            Call("bad-range", """{"path":"last","start_line":3,"end_line":1}"""),
            [new CallStarted("unclosed", Read), new ArgumentsDelta("unclosed", First)],
            [new ArgumentsDelta("no-start", First)],
            [.. Call("closed", First), new ArgumentsDelta("closed", " ")]
        ];
        foreach (var tail in invalid)
        {
            var reader = new RecordingReader();
            ModelEvent[] batch = [.. Call("first-call", First), .. tail, new ResponseCompleted()];
            var model = new RecordingModel(batch, [new TextDelta("No operations."), new ResponseCompleted()]);
            var turn = await new AgentLoop(model, [reader]).RunAsync("question");
            if (tail[0] is CallStarted { Id: "bad-range" })
            {
                Expect(turn.Status == TurnStatus.Completed && turn.Steps[0].Exchanges is
                    [{ Result.Status: ToolStatus.Skipped }, { Result.Status: ToolStatus.InvalidArguments }] && reader.Started.Count == 0,
                    "Bad range dispatched a prefix or failed to return correction feedback.");
                continue;
            }
            Expect(turn is { Status: TurnStatus.InvalidResponse, RequestNumber: 1 } &&
                !string.IsNullOrWhiteSpace(turn.Error), "Expected a rejection with a request number and reason.");
            Expect(turn.Steps.IsEmpty && reader.Started.Count == 0, "Dispatched the valid prefix of an invalid batch.");
        }
    }

    internal static async Task CancelledCall(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reader = new RecordingReader();
        ModelEvent[] batch =
        [
            .. Call("a", First), .. Call("b", """{"path":"blocked"}"""),
            .. Call("c", """{"path":"last"}"""), new ResponseCompleted()
        ];
        var model = new RecordingModel(batch);
        var pending = new AgentLoop(model, [reader]).RunAsync("question", stop.Token);
        var reached = await Task.WhenAny(reader.Entered.Task, pending, Task.Delay(TimeSpan.FromSeconds(5), stop.Token));
        await stop.CancelAsync();
        var turn = await pending;
        Expect(reached == reader.Entered.Task, "The blocked read never started.");

        Expect(turn.Status == TurnStatus.Cancelled && reader.ObservedCancellation, "The running read missed cancellation.");
        Expect(model.Requests.Count == 1 && reader.Started is ["first", "blocked"], "Work started after cancellation.");
        Expect(turn.Steps.Single().Exchanges is
        [
        { Call.Id: "a", Result.Status: ToolStatus.Completed },
        { Call.Id: "b", Result.Status: ToolStatus.Cancelled },
        { Call.Id: "c", Result.Status: ToolStatus.Skipped }
        ], "Expected exactly one terminal result per call.");
    }

    internal static async Task MixedBatch()
    {
        foreach (var missing in new[] { "missing", "io-error" })
        {
            var reader = new RecordingReader();
            var model = new RecordingModel(
                [
                    new CallStarted("a", Read), new ArgumentsDelta("a", """{"path":"""),
                    .. Call("b", $$"""{"path":"{{missing}}"}"""),
                    .. Call("c", """{"path":"last"}"""),
                    new ArgumentsDelta("a", "\"first\",\"end_line\":1}"),
                    new CallCompleted("a"), new ResponseCompleted()
                ],
                [new TextDelta("Done."), new ResponseCompleted()]);

            var turn = await new AgentLoop(model, [reader]).RunAsync("question");
            Expect(turn.Status == TurnStatus.Completed && model.Requests.Count == 2, "Did not resume after failure.");
            Expect(reader.Started.SequenceEqual(["first", missing, "last"]), "Wrong order or retried a read.");
            var results = model.Requests[1].History.Single().Exchanges;
            Expect(results is
            [
            { Call.Id: "a", Result: { Status: ToolStatus.Completed, Content: "alpha" } },
            { Call.Id: "b", Result.Status: ToolStatus.Failed },
            { Call.Id: "c", Result: { Status: ToolStatus.Completed, Content: "third result" } }
            ], "Results were lost or paired with the wrong call.");
            var reason = missing == "missing" ? "File not found: missing" : "Read error.";
            Expect(results[1].Result.Content == reason, "Lost the failure reason.");
        }
    }

    internal static async Task RequestLimit()
    {
        var reader = new RecordingReader();
        ModelEvent[] batch = [.. Call("same-id", First), new ResponseCompleted()];
        var model = new RecordingModel(batch, batch, batch);
        var turn = await new AgentLoop(model, [reader], maxRequests: 3).RunAsync("question");
        Expect(turn.Status == TurnStatus.RequestLimit && turn.RequestNumber == 3 && model.Requests.Count == 3,
            "Request limit not enforced.");
        Expect(turn.Steps.Length == 2 && reader.Started.Count == 2 && turn.Diagnostics!.Requests[^1].Dispatched == 0,
            "Call IDs must be scoped to the response, with no dispatch on the reserved answer.");
    }

    internal static async Task CliExamples()
    {
        foreach (var name in new[] { "CompleteCall", "MixedBatch" })
        {
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            var code = await ReplayCommand.RunAsync(["--replay", name], output, TextWriter.Null, CancellationToken.None);
            var text = output.ToString();
            Expect(code == 0 && text.Contains("guide.txt:2 — Run the offline checks.", StringComparison.Ordinal)
                && text.Contains("Turn Completed (model requests: 2)", StringComparison.Ordinal), "Incomplete CLI output.");
            Expect(text.Contains("read_file [draft] Failed", StringComparison.Ordinal) == (name == "MixedBatch"),
                "Missing or unexpected CLI failure.");
        }

        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        var cancelled = await ReplayCommand.RunAsync(["--replay", "CompleteCall"], TextWriter.Null, TextWriter.Null, stop.Token);
        Expect(cancelled == 130, "CLI ignored cancellation.");

        using var error = new StringWriter(CultureInfo.InvariantCulture);
        var bad = await ReplayCommand.RunAsync(["--replay", "invalid"], TextWriter.Null, error, CancellationToken.None);
        Expect(bad == 2 && error.ToString().Contains("Usage", StringComparison.Ordinal), "Invalid command accepted.");
    }
}
