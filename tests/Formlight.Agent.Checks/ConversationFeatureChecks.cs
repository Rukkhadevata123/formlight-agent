using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using static Formlight.Agent.Checks.DeskFixture;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ConversationFeatureChecks
{
    internal static async Task AsideIsolation()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.Home, "settings.json");
        var options = await ConfigureAsync(path, default, "--root", files.First);
        var choice = options.Providers.Choices().Single();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
            BeforeResponse = (index, token) =>
            {
                if (index != 0)
                    return Task.CompletedTask;
                running.SetResult();
                return finish.Task.WaitAsync(token);
            }
        };
        await using var desk = Open(options, transport);
        var id = await desk.StartAsync(new("MAIN-QUESTION", "local", choice, true, null, null, false));
        await running.Task;
        var turn = desk.Current(id)!.Turn.TurnId;
        Expect(SideQuestion.Parse(" /btw  为什么 ") == "为什么" && SideQuestion.Parse("/btwice") is null &&
            !desk.Queue(id, turn, "/btw private") && !desk.Interrupt(id, turn, "/btw private") &&
            desk.Queue(id, turn, "QUEUED"), "Aside parsing or queue setup failed.");
        var before = JsonSerializer.Serialize(desk.Read(id, 1));
        var reply = await desk.AskAsideAsync(id, turn, choice, "SIDE-QUESTION", null, default);
        var wire = transport.Requests[1].GetRawText();
        Expect(reply is { Status: TurnStatus.Completed, RequestNumber: 1, Steps: [{ Text: "SIDE-ANSWER" }] } &&
            CostSummary.Include(reply).Totals is [{ Currency: "CNY", Reported: true, Amount: 0.03m }] &&
            reply.TotalUsage() == (23, 7) && reply.Diagnostics!.Requests[0].Input!.Parts.Any(p => p.Source == InputSource.Quote) &&
            !transport.Requests[1].TryGetProperty("tools", out _) && wire.Contains("MAIN-QUESTION", StringComparison.Ordinal) &&
            !wire.Contains("QUEUED", StringComparison.Ordinal) && JsonSerializer.Serialize(desk.Read(id, 1)) == before &&
            desk.Current(id)!.Turn.FollowUps.Length == 1, "Aside modified or leaked the running turn.");
        finish.SetResult();
        await FinishedAsync(desk, id, default);
        Expect(desk.Read(id, 3) is [{ Answer: "MAIN-ANSWER", Instructions.IsEmpty: true },
        { FromQueue: true, Prompt: "QUEUED", PriorCosts: { Missing: 1, Totals.IsEmpty: true } }] && transport.Requests.Count == 3 &&
            !transport.Requests[2].GetRawText().Contains("SIDE-", StringComparison.Ordinal), "Aside entered main usage or history.");

        using var http = new HttpClient(new ResponseFixture(Answer("CLI-ASIDE")));
        using var output = new StringWriter();
        using var trace = new StringWriter();
        var exit = await new AskCommand(http).RunAsync(["ask", "--settings", path, "--resume", id.ToString(),
            "/btw Explain."], output, trace, default);
        Expect(exit == 0 && output.ToString().Trim() == "CLI-ASIDE" &&
            trace.ToString().Contains("Aside cost unknown", StringComparison.Ordinal) &&
            options.Home.Store.Recent(id).Count() == 2, "CLI aside was not separate.");
    }

    internal static async Task BranchAndQuote()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.Home, "settings.json");
        var options = await ConfigureAsync(path, default, "--root", files.First);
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
                3 => Answer("BRANCH"),
                4 => Answer("QUOTED"),
                _ => throw new InvalidOperationException("Unexpected request.")
            }
        };
        await using var desk = Open(options, transport);
        var id = await desk.StartAsync(new("ORIGINAL-FIRST", "local", choice, true, null, null, false, Record: true));
        await FinishedAsync(desk, id, default);
        var first = store.At(id, 1);
        var preview = first.Result.Steps[0].Exchanges.Single().Result.OutputId!.Value.ToString();
        var quote = ConversationQuote.Select(first, true, 6, 15);
        Expect(quote.Text == "ONLY-THIS", "Wrong UTF-16 selection.");
        Reject(() => ConversationQuote.Select(first, true, 5, 12));
        Reject(() => ConversationQuote.Select(first, true, 1, 100));
        Reject(() => store.VerifyQuote(quote with { Text = "forged" }, null));
        Reject(() => store.VerifyQuote(quote, id));
        Reject(() => store.Fork(first.Location with { TurnId = Guid.NewGuid() }));
        await desk.StartAsync(new("ORIGINAL-NEXT", "local", choice, false, id, first.TurnId, false));
        await FinishedAsync(desk, id, default);
        var original = JsonSerializer.Serialize(desk.Read(id, 2));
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
        await FinishedAsync(desk, branch, default);
        var continued = transport.Requests[3].GetRawText();
        Expect(continued.Contains("ORIGINAL-FIRST", StringComparison.Ordinal) && continued.Contains("ONLY-THIS", StringComparison.Ordinal) &&
            !continued.Contains("ORIGINAL-NEXT", StringComparison.Ordinal) && !continued.Contains(preview, StringComparison.Ordinal) &&
            !File.Exists(Path.Combine(files.First, "fork.txt")) && store.At(branch, 2).PriorCosts!.Missing == 0,
            "Fork omitted the selected answer, copied a later task or retained a preview or charge.");

        var cited = await desk.StartAsync(new("explain", "local", choice, false, null, null, false, Record: true,
            Inputs: new() { Quotes = [quote] }));
        await FinishedAsync(desk, cited, default);
        var request = transport.Requests[4].GetRawText();
        Expect(request.Contains("ONLY-THIS", StringComparison.Ordinal) && !request.Contains("right", StringComparison.Ordinal) &&
            !request.Contains("ORIGINAL-FIRST", StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(store.At(cited, 1)).Contains("ONLY-THIS", StringComparison.Ordinal) &&
            original == JsonSerializer.Serialize(desk.Read(id, 2)), "Quote leaked adjacent text or modified source.");
        desk.Delete(desk.Threads().Single(t => t.Id == id));
        Reject(() => store.VerifyQuote(quote, cited));
        Expect(new AgentHome(path).Store.At(branch, 1).Answer == inherited.Answer, "Fork depended on deleted source.");
    }

    internal static async Task ExplicitMemory()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        var path = Path.Combine(files.Home, "settings.json");
        var options = await ConfigureAsync(path, default, "--root", files.First, "--workspace", "other", files.Second);
        var choice = options.Providers.Choices().Single();
        var transport = new ResponseFixture(Answer("Seed"), Answer("Here"), Answer("Shared"), Answer("Other"));
        await using var desk = Open(options, transport);
        var id = await desk.StartAsync(new("remember nothing automatically", "local", choice, false, null, null, false));
        await FinishedAsync(desk, id, default);
        var store = options.Home.Store;
        var first = store.At(id, 1);
        Expect(store.Memories(id, first.Target).Length == 0, "Memory created without a user action.");
        var personal = store.Remember(first.Location, MemoryScope.Conversation, "LOCAL-FACT");
        var shared = store.Remember(first.Location, MemoryScope.Workspace, "DIRECTORY-FACT");
        Reject(() => store.Remember(first.Location, MemoryScope.Workspace, "DIRECTORY-FACT"));
        Reject(() => store.Remember(first.Location, MemoryScope.Workspace, new string('x', 513)));
        Reject(() => store.Remember(first.Location with { TurnId = Guid.NewGuid() }, MemoryScope.Conversation, "wrong"));
        Expect(new AgentHome(path).Store.Memories(id, first.Target).Length == 2 &&
            store.Memories(null, first.Target with { DirectoryId = "replacement" }).Length == 0,
            "Memory did not survive reload or followed a replaced directory.");
        await desk.StartAsync(new("check", "local", choice, false, id, first.TurnId, false, Record: true));
        await FinishedAsync(desk, id, default);
        var recorded = store.At(id, 2);
        Expect(transport.Requests[1].GetRawText().Contains("LOCAL-FACT", StringComparison.Ordinal) &&
            recorded.Result.Diagnostics!.Requests[0].Input!.Parts.Count(p => p.Source == InputSource.Memory) == 2 &&
            !JsonSerializer.Serialize(recorded).Contains("DIRECTORY-FACT", StringComparison.Ordinal), "Wrong memory injection or recording.");
        foreach (var project in new[] { "local", "other" })
        {
            var next = await desk.StartAsync(new("new", project, choice, false, null, null, false));
            await FinishedAsync(desk, next, default);
            var request = transport.Requests[^1].GetRawText();
            Expect(!request.Contains("LOCAL-FACT", StringComparison.Ordinal) &&
                request.Contains("DIRECTORY-FACT", StringComparison.Ordinal) == (project == "local"), "Wrong memory scope.");
        }
        var fork = desk.Fork(first.Location);
        Expect(store.Memories(fork, first.Target) is [var only] && only == shared, "Private conversation memory followed a fork.");
        var original = store.NotesForDeletion(id);
        var confirmed = desk.Threads().Single(t => t.Id == id);
        desk.ForgetMemory(id, personal.Id);
        Expect(store.Memories(id, first.Target) is [{ Scope: MemoryScope.Workspace }], "Removal affected another note.");
        RejectDelete(() => desk.Delete(confirmed, original));
        desk.Delete(confirmed, store.NotesForDeletion(id));
        Expect(store.Memories(fork, first.Target).Length == 0, "Deleted source left a workspace memory behind.");
    }

    internal static async Task ConversationCli()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.Home, "settings.json");
        var options = await ConfigureAsync(path, default, "--root", files.First);
        var service = new ResponseFixture(Answer("leftRIGHT"), Answer("quoted"));
        using var http = new HttpClient(service);
        var cli = new AskCommand(http);
        using var trace = new StringWriter();
        async Task<string> Run(params string[] args)
        {
            using var output = new StringWriter();
            var code = await cli.RunAsync(args, output, trace, default);
            Expect(code == 0, $"Unexpected CLI rejection: {trace}");
            return output.ToString().Trim();
        }
        string[] settings = ["--settings", path];
        await Run(["ask", .. settings, "--root", files.First, "seed"]);
        var origin = options.Home.Store.Latest().Single();
        var id = origin.ConversationId.ToString();
        var note = await Run(["remember", id, "1", "conversation", "private-note", .. settings]);
        var list = await Run(["memories", id, .. settings]);
        Expect(list.Contains(note, StringComparison.Ordinal), "Missing note.");
        var fork = await Run(["fork", id, "1", .. settings]);
        Expect(await Run(["memories", fork, .. settings]) == "[]", "Private notes passed to CLI fork.");
        await Run(["forget", id, note, .. settings]);
        Expect(await Run(["memories", id, .. settings]) == "[]", "Failed to forget note.");
        await Run(["ask", .. settings, "--root", files.First, "--quote", $"{id}:1:answer:5-9", "different"]);
        var sent = service.Requests[1].GetRawText();
        Expect(service.Requests.Count == 2 && sent.Contains("RIGHT", StringComparison.Ordinal) &&
            !sent.Contains("leftRIGHT", StringComparison.Ordinal), "CLI quote or offline commands sent extra data.");
    }

    private static void Reject(Action change)
    {
        try { change(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Stale or invalid conversation operation was accepted.");
    }
}
