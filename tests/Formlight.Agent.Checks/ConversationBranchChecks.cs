using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ConversationBranchChecks
{
    internal static async Task AsideIsolation(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var path = files.Settings;
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var gate = new ResponseGate();
        var charged = UsageAnswer(new
        {
            input_tokens = 23,
            output_tokens = 7,
            total_tokens = 30,
            cost = 0.03m,
            cost_currency = "CNY"
        }, "SIDE-ANSWER");
        var transport = new ResponseFixture(Answer("MAIN-ANSWER"), charged, Answer("NEXT"))
        {
            BeforeResponse = gate.BeforeResponse
        };
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("MAIN-QUESTION", "local", choice, true, null, null, false));
        await gate.WaitAsync(token);
        var turn = desk.Current(id)!.Turn.TurnId;
        Expect(SideQuestion.Parse(" /btw  为什么 ") == "为什么" && SideQuestion.Parse("/btwice") is null &&
            !desk.Queue(id, turn, "/btw private") && !desk.Interrupt(id, turn, "/btw private") &&
            desk.Queue(id, turn, "QUEUED"), "Aside parsing or queue setup failed.");
        var before = JsonSerializer.Serialize(desk.Read(id, 1));
        var reply = await desk.AskAsideAsync(id, turn, choice, "SIDE-QUESTION", null, token);
        var wire = transport.Requests[1].GetRawText();
        var users = transport.Requests[1].GetProperty("input").EnumerateArray()
            .Where(part => part.TryGetProperty("role", out var role) && role.ValueEquals("user"))
            .Select(part => part.GetProperty("content")[0].GetProperty("text").GetString()).ToArray();
        Expect(users is [var background, "SIDE-QUESTION"] && background!.Contains("MAIN-QUESTION", StringComparison.Ordinal),
            "Aside background and question were merged, reordered or given an unexpected role.");
        Expect(reply is { Status: TurnStatus.Completed, RequestNumber: 1, Steps: [{ Text: "SIDE-ANSWER" }] } &&
            CostSummary.Include(reply).Totals is [{ Currency: "CNY", Reported: true, Amount: 0.03m }] &&
            reply.TotalUsage() == (23, 7) && reply.Diagnostics!.Requests[0].Input!.Parts.Any(p => p.Source == InputSource.Quote) &&
            !transport.Requests[1].TryGetProperty("tools", out _) && wire.Contains("MAIN-QUESTION", StringComparison.Ordinal) &&
            !wire.Contains("QUEUED", StringComparison.Ordinal) && JsonSerializer.Serialize(desk.Read(id, 1)) == before &&
            desk.Current(id)!.Turn.FollowUps.Length == 1, "Aside modified or leaked the running turn.");
        gate.Release();
        await FinishedAsync(desk, id, token);
        Expect(desk.Read(id, 3) is [{ Answer: "MAIN-ANSWER", Instructions.IsEmpty: true },
        { FromQueue: true, Prompt: "QUEUED", PriorCosts: { Missing: 1, Totals.IsEmpty: true } }] && transport.Requests.Count == 3 &&
            !transport.Requests[2].GetRawText().Contains("SIDE-", StringComparison.Ordinal), "Aside entered main usage or history.");

        using var http = new HttpClient(new ResponseFixture(Answer("CLI-ASIDE")));
        using var output = new StringWriter();
        using var trace = new StringWriter();
        var exit = await new AskCommand(http).RunAsync(["ask", "--settings", path, "--resume", id.ToString(),
            "/btw Explain."], output, trace, token);
        Expect(exit == 0 && output.ToString().Trim() == "CLI-ASIDE" &&
            trace.ToString().Contains("Aside cost unknown", StringComparison.Ordinal) &&
            options.Home.Store.Recent(id).Count() == 2, "CLI aside was not separate.");
    }

    internal static async Task BranchAndQuote(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var path = files.Settings;
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var store = options.Home.Store;
        const string patch = """{"patch":"*** Begin Patch\n*** Add File: fork.txt\n+pending\n*** End Patch\n"}""";
        var stage = 0;
        var transport = new ResponseFixture
        {
            Respond = body => stage++ switch
            {
                0 => ToolStream("preview", "apply_patch", patch),
                1 => Answer("left🌿ONLY-THISright " + JsonElement.Parse(LastOutput(body.GetProperty("input"))).GetProperty("callId").GetString()),
                2 => Answer("ORIGINAL-LATER"),
                3 => Answer("SAME-QUOTED"),
                4 => Answer("BRANCH"),
                5 => Answer("QUOTED"),
                _ => throw new InvalidOperationException("Unexpected request.")
            }
        };
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("ORIGINAL-FIRST", "local", choice, true, null, null, false, Record: true));
        await FinishedAsync(desk, id, token);
        var first = store.At(id, 1);
        var preview = first.Result.Steps[0].Exchanges.Single().Result.OutputId!.Value.ToString();
        var quote = ConversationQuote.Select(first, QuoteKind.Answer, 6, 15);
        Expect(quote.Text == "ONLY-THIS", "Wrong UTF-16 selection.");
        Reject(() => ConversationQuote.Select(first, QuoteKind.Answer, 5, 12));
        Reject(() => ConversationQuote.Select(first, QuoteKind.Answer, 1, 100));
        Reject(() => store.VerifyQuote(quote with { Text = "forged" }, null));
        // P2.2 extends quoting to allow same-conversation and saved tool-receipt references.
        store.VerifyQuote(quote, id);
        var receipts = ConversationQuote.QuotableReceipts(first);
        Expect(receipts is [{ CallId: "preview", ToolName: "apply_patch" }], "Missing saved tool receipt for quoting.");
        var toolBody = ConversationQuote.Body(first, QuoteKind.ToolResult, "preview", 0);
        var pendingStart = toolBody.IndexOf("pending", StringComparison.Ordinal);
        Expect(pendingStart >= 0 && !toolBody.Contains(preview, StringComparison.Ordinal),
            $"Tool receipt quote body omitted diff or leaked outputId handle: {toolBody}");
        var toolQuote = ConversationQuote.Select(first, QuoteKind.ToolResult, pendingStart, pendingStart + 7, "preview", 0);
        Expect(toolQuote.Text == "pending" && toolQuote.ToolName == "apply_patch", "Wrong tool receipt quote.");
        store.VerifyQuote(toolQuote, id);
        Reject(() => store.VerifyQuote(toolQuote with { ToolName = "bash" }, id));
        Reject(() => store.VerifyQuote(toolQuote with { CallId = "other" }, id));
        Reject(() => ConversationQuote.Select(first, QuoteKind.ToolResult, 0, 4, "missing"));
        Reject(() => store.Fork(first.Location with { TurnId = Guid.NewGuid() }));
        await desk.StartAsync(new("ORIGINAL-NEXT", "local", choice, false, id, first.TurnId, false));
        await FinishedAsync(desk, id, token);
        Expect(!transport.Requests[2].GetRawText().Contains(preview, StringComparison.Ordinal),
            "An expired preview quoted by the assistant reached the next request.");
        var second = store.At(id, 2);
        await desk.StartAsync(new("same-thread-quote", "local", choice, false, id, second.TurnId, false,
            Inputs: new() { Quotes = [quote, toolQuote] }));
        await FinishedAsync(desk, id, token);
        var sameThreadWire = transport.Requests[3].GetRawText();
        Expect(sameThreadWire.Contains("ONLY-THIS", StringComparison.Ordinal) &&
            sameThreadWire.Contains("pending", StringComparison.Ordinal) &&
            !sameThreadWire.Contains(preview, StringComparison.Ordinal),
            "Same-conversation answer and tool-receipt quotes were not delivered cleanly.");
        var original = JsonSerializer.Serialize(desk.Read(id, 3));
        var branch = desk.Fork(first.Location);
        var inherited = store.At(branch, 1);
        Expect(inherited.ConversationId != id && inherited.TurnId != first.TurnId && inherited.Inherited?.Source == first.Location &&
            inherited.Answer!.StartsWith("left🌿ONLY-THISright", StringComparison.Ordinal) && inherited is
            {
                Editing: false, ReviewedTurn: null, FollowUps.IsEmpty: true,
                PriorCosts: null, Result: { RequestNumber: 0, Steps.IsEmpty: true, Recording: null }
            } &&
            !JsonSerializer.Serialize(inherited).Contains(preview, StringComparison.Ordinal), "Fork inherited live state.");
        await desk.StartAsync(new("continue", "local", choice, false, branch, inherited.TurnId, false));
        await FinishedAsync(desk, branch, token);
        var continued = transport.Requests[4].GetRawText();
        Expect(continued.Contains("ORIGINAL-FIRST", StringComparison.Ordinal) && continued.Contains("ONLY-THIS", StringComparison.Ordinal) &&
            !continued.Contains("ORIGINAL-NEXT", StringComparison.Ordinal) && !continued.Contains(preview, StringComparison.Ordinal) &&
            !File.Exists(Path.Combine(files.First, "fork.txt")) && store.At(branch, 2).PriorCosts!.Missing == 0,
            "Fork omitted the selected answer, copied a later task or retained a preview or charge.");

        var cited = await desk.StartAsync(new("explain", "local", choice, false, null, null, false, Record: true,
            Inputs: new() { Quotes = [quote, toolQuote] }));
        await FinishedAsync(desk, cited, token);
        var request = transport.Requests[5].GetRawText();
        Expect(request.Contains("ONLY-THIS", StringComparison.Ordinal) && request.Contains("pending", StringComparison.Ordinal) &&
            !request.Contains("right", StringComparison.Ordinal) &&
            !request.Contains("ORIGINAL-FIRST", StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(store.At(cited, 1)).Contains("ONLY-THIS", StringComparison.Ordinal) &&
            original == JsonSerializer.Serialize(desk.Read(id, 3)), "Quote leaked adjacent text or modified source.");
        Expect(desk.CanQuote(quote) && desk.CanQuote(toolQuote), "Valid quotes reported unavailable before deletion.");
        desk.Delete(desk.Threads().Single(t => t.Id == id));
        Expect(!desk.CanQuote(quote) && !desk.CanQuote(toolQuote), "Deleted source left unsent quotes valid.");
        Reject(() => store.VerifyQuote(quote, cited));
        Reject(() => store.VerifyQuote(toolQuote, cited));
        Expect(store.At(cited, 1).AttachmentLabels.Length == 2 &&
            new AgentHome(path).Store.At(branch, 1).Answer == inherited.Answer,
            "Deleting source affected already-sent quote labels or an existing fork.");

        // Confirm LF normalization, UTF-16 boundaries and 4096-unit limit on emoji tool results.
        var emojiStore = new ConversationStore(Path.Combine(files.Home, "emoji-quotes"));
        var target = new WorkspaceBinding("local", "main", "main", null, "local:TEST", "dir-emoji");
        var emojiPayload = JsonSerializer.Serialize(new
        {
            callId = Guid.NewGuid().ToString(),
            outcome = "Completed",
            cleanup = "Complete",
            data = new { exitCode = 0, outputTruncated = false, stdout = "A\r\n🚀B\r\n" + new string('z', 4100), stderr = "⚠️ERR" }
        });
        Guid emojiConv;
        using (var turn = emojiStore.Begin(target, "emoji tool check"))
        {
            emojiConv = turn.Snapshot.ConversationId;
            var tool = Tools.WorkspaceTools.ReadFile((_, _, _, _) => Task.FromResult(new ToolResult(ToolStatus.Completed, emojiPayload)));
            var model = new RecordingModel([.. Call("emoji-call", """{"path":"emoji.log"}"""), new ResponseCompleted()],
                [new TextDelta("done"), new ResponseCompleted()]);
            await new AgentLoop(model, [tool]).RunAsync(turn, token);
        }
        var savedEmoji = emojiStore.At(emojiConv, 1);
        var normalizedTool = ConversationQuote.Body(savedEmoji, QuoteKind.ToolResult, "emoji-call", 0);
        Expect(normalizedTool.StartsWith("A\n🚀B\n", StringComparison.Ordinal) && normalizedTool.Contains("stderr:\n⚠️ERR", StringComparison.Ordinal),
            "Tool receipt did not normalize CRLF to LF or combine stderr.");
        Expect(ConversationQuote.Select(savedEmoji, QuoteKind.ToolResult, 2, 5, "emoji-call", 0).Text == "🚀B",
            "Emoji tool selection failed at valid surrogate boundary.");
        Reject(() => ConversationQuote.Select(savedEmoji, QuoteKind.ToolResult, 3, 5, "emoji-call", 0)); // Split high/low surrogate of 🚀
        Reject(() => ConversationQuote.Select(savedEmoji, QuoteKind.ToolResult, 0, 4097, "emoji-call", 0)); // Exceeds 4096 limit
        Reject(() => ConversationQuote.Select(savedEmoji, QuoteKind.ToolResult, 1, 2, "emoji-call", 0)); // Whitespace only
    }
}
