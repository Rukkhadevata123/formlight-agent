using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ConversationFeatureChecks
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

    internal static async Task ExplicitMemory(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        var path = files.Settings;
        var options = await ConfigureAsync(path, token, "--root", files.First, "--workspace", "other", files.Second);
        var choice = options.Providers.Choices().Single();
        var transport = new ResponseFixture(Answer("Seed"), Answer("Here"), Answer("Shared"), Answer("Other"));
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("remember nothing automatically", "local", choice, false, null, null, false));
        await FinishedAsync(desk, id, token);
        var store = options.Home.Store;
        var first = store.At(id, 1);
        Expect(store.Memories(id, first.Target).Length == 0, "Memory created without a user action.");
        var personal = store.Remember(first.Location, MemoryScope.Conversation, "LOCAL-FACT");
        var shared = store.Remember(first.Location, MemoryScope.Workspace, "DIRECTORY-FACT",
            MemoryKind.Fact, ["guide.txt"]);
        Reject(() => store.Remember(first.Location, MemoryScope.Workspace, "DIRECTORY-FACT"));
        Reject(() => store.Remember(first.Location, MemoryScope.Workspace, new string('x', 513)));
        Reject(() => store.Remember(first.Location, MemoryScope.Workspace, "bad path", paths: ["../escape.txt"]));
        Reject(() => store.Remember(first.Location with { TurnId = Guid.NewGuid() }, MemoryScope.Conversation, "wrong"));
        Expect(new AgentHome(path).Store.Memories(id, first.Target).Length == 2 &&
            store.Memories(null, first.Target with { DirectoryId = "replacement" }).Length == 0,
            "Memory did not survive reload or followed a replaced directory.");
        // Disable workspace memory -> still visible for management, omitted from recall.
        var disabled = store.UpdateMemory(id, shared.Id, new(Enabled: false));
        Expect(!disabled.Enabled &&
            store.Memories(id, first.Target, enabledOnly: false).Length == 2 &&
            store.Memories(id, first.Target, enabledOnly: true).Single().Id == personal.Id,
            "Disabled memory was not separated between management and recall.");
        // Re-enable and edit text/kind -> persists and rejects stale deletion snapshot.
        var beforeEdit = store.NotesForDeletion(id);
        shared = store.UpdateMemory(id, shared.Id, new(Text: "DIRECTORY-FACT", Enabled: true, Kind: MemoryKind.Preference));
        Reject(() => desk.Delete(desk.Threads().Single(t => t.Id == id), beforeEdit));
        await desk.StartAsync(new("check", "local", choice, false, id, first.TurnId, false, Record: true));
        await FinishedAsync(desk, id, token);
        var recorded = store.At(id, 2);
        var memoryParts = recorded.Result.Diagnostics!.Requests[0].Input!.Parts.Where(p => p.Source == InputSource.Memory).ToArray();
        Expect(transport.Requests[1].GetRawText().Contains("LOCAL-FACT", StringComparison.Ordinal) &&
            memoryParts.Length == 2 && memoryParts.All(p => p.Location == first.Location) &&
            !JsonSerializer.Serialize(recorded).Contains("DIRECTORY-FACT", StringComparison.Ordinal),
            "Wrong memory injection, source location diagnostics or recording.");
        foreach (var project in new[] { "local", "other" })
        {
            var next = await desk.StartAsync(new("new", project, choice, false, null, null, false));
            await FinishedAsync(desk, next, token);
            var request = transport.Requests[^1].GetRawText();
            Expect(!request.Contains("LOCAL-FACT", StringComparison.Ordinal) &&
                request.Contains("DIRECTORY-FACT", StringComparison.Ordinal) == (project == "local"), "Wrong memory scope.");
        }
        // P2.3 invariant: excluding the source turn hides its memories from recall and lookup.
        var excludedThread = desk.SelectHistory(desk.Threads().Single(t => t.Id == id), first.Location, HistoryChoice.Exclude);
        Expect(store.Memories(id, first.Target).Length == 0, "Excluded source turn still exposed its memories.");
        desk.SelectHistory(excludedThread, first.Location, HistoryChoice.Auto);
        var fork = desk.Fork(first.Location);
        Expect(store.Memories(fork, first.Target) is [var only] && only == shared, "Private conversation memory followed a fork.");
        var original = store.NotesForDeletion(id);
        var confirmed = desk.Threads().Single(t => t.Id == id);
        desk.ForgetMemory(id, personal.Id);
        Expect(store.Memories(id, first.Target) is [{ Scope: MemoryScope.Workspace }], "Removal affected another note.");
        Reject(() => desk.Delete(confirmed, original));
        desk.Delete(confirmed, store.NotesForDeletion(id));
        Expect(store.Memories(fork, first.Target).Length == 0, "Deleted source left a workspace memory behind.");
    }

    internal static async Task ProjectMemoryLifecycle(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var sameA = Directory.CreateDirectory(files.First).FullName;
        var sameB = Directory.CreateDirectory(Path.Combine(files.Home, "twin", Path.GetFileName(sameA))).FullName;
        await new Integration.GitChecks(token).SeedAsync(sameA);
        var sessionFile = Path.Combine(sameA, "Session.cs");
        File.WriteAllText(sessionFile, "public sealed class LocalWorkspaceSession { private readonly Lazy<Task> _close = new(() => Task.CompletedTask); }\n");
        File.WriteAllText(Path.Combine(sameB, "Session.cs"), "public sealed class OtherCopy { }\n");
        // Leave an uncommitted tracked change so read-only Git review can run cleanly.
        File.WriteAllText(Path.Combine(sameA, "Bounds.cs"), "static int Last(int[] a) => a[a.Length];\n");

        var options = await ConfigureAsync(files.Settings, token, "--root", sameA, "--workspace", "twin", sameB);
        var choice = options.Providers.Choices().Single();
        var store = options.Home.Store;
        var step = 0;
        var transport = new ResponseFixture
        {
            Respond = body => step++ switch
            {
                0 => ToolStream("read-session", "read_file", """{"path":"Session.cs"}"""),
                1 => Answer("`LocalWorkspaceSession` uses `Lazy<Task>` in `Session.cs` because concurrent disposal must share one shutdown task. Always run tests with Release."),
                2 => Answer("{\"findings\":[{\"severity\":\"P1\",\"path\":\"Bounds.cs\",\"line\":1,\"issue\":\"Out of bounds\",\"evidence\":\"Index uses Length.\",\"verify\":\"Call Last([1]).\"}],\"limitations\":\"Static review only.\"}"),
                3 => Answer("Unrelated check done."),
                4 => Answer("Conflict turn: switch tests to Debug instead of Release, avoid PowerShell, and use token sk-secret1234567890abcdef."),
                5 => Answer("Read disabled check."),
                6 => Answer("Write disabled check."),
                7 => Answer("Relevance ranking check."),
                8 => Answer("Stale unrelated check."),
                9 => Answer("Stale relevant check."),
                10 => Answer("Reverified check."),
                11 => Answer("Twin same-name isolation check."),
                _ => throw new InvalidOperationException($"Unexpected request {step}.")
            }
        };

        await using var desk = Open(options, transport, token);
        // 1. Seed a normal completed turn; candidates must NOT be injected automatically.
        var originId = await desk.StartAsync(new("以后文档示例优先用 PowerShell。分析 Session.cs 里为什么用 Lazy<Task> 关闭会话？",
            "local", choice, false, null, null, false));
        await FinishedAsync(desk, originId, token);
        var originTurn = store.At(originId, 1);
        Expect(store.Memories(originId, originTurn.Target).Length == 0, "Candidate extraction wrote memories without confirmation.");

        var initialProposals = MemoryCandidates.Extract(originTurn, []);
        Expect(initialProposals.Candidates.Any(c => c.Kind == MemoryKind.Preference && c.Text.Contains("PowerShell", StringComparison.Ordinal)) &&
            initialProposals.Candidates.Any(c => c.Kind == MemoryKind.Fact && c.Paths.Contains("Session.cs", StringComparer.Ordinal) &&
                c.Text.Contains("Lazy<Task>", StringComparison.Ordinal)),
            "Candidate extraction missed user preference or file-linked repository fact.");

        // 2. Read-only Review mode must disable ProposeMemories and yield zero candidates.
        var reviewId = await desk.StartAsync(new("审查未提交改动", "local", choice, false, null, null, false,
            Inputs: new() { Review = new ReviewTarget() }));
        await FinishedAsync(desk, reviewId, token);
        var reviewTurn = store.At(reviewId, 1);
        Expect(reviewTurn.Settings.Single(s => s.Name == "proposeMemories") is { Value: "False", Adjustment: not null } &&
            MemoryCandidates.Extract(reviewTurn, []).Candidates.IsEmpty &&
            MemoryCandidates.Extract(reviewTurn, []).SuppressedReason is not null,
            "Read-only review mode produced candidate memories or failed to record suppression.");

        // Confirm preference + fact from origin turn, capturing real file hashes and Git branch/commit.
        var prefCandidate = initialProposals.Candidates.First(c => c.Kind == MemoryKind.Preference);
        var factCandidate = initialProposals.Candidates.First(c => c.Kind == MemoryKind.Fact);
        var savedPref = await desk.RememberAsync(originTurn, MemoryScope.Workspace, prefCandidate.Text,
            MemoryKind.Preference, prefCandidate.Paths, token);
        var savedFact = await desk.RememberAsync(originTurn, MemoryScope.Workspace, factCandidate.Text,
            MemoryKind.Fact, ["Session.cs"], token);
        Expect(savedFact.FileStamps is [{ Path: "Session.cs", Hash.Length: 64 }] && savedPref.FileStamps.IsEmpty,
            "Fact did not capture file hash or preference captured unnecessary file stamps.");

        // 3. Deduplication after confirmation.
        var afterSave = MemoryCandidates.Extract(originTurn, store.Memories(originId, originTurn.Target));
        Expect(afterSave.DeduplicatedCount >= 2 &&
            !afterSave.Candidates.Any(c => c.Text == prefCandidate.Text || c.Text == factCandidate.Text),
            "Confirmed candidates were not deduplicated.");

        // Confirm disabled memory is not injected while enabled memory is injected.
        await desk.UpdateMemoryAsync(originId, savedFact.Id, new(Enabled: false), originTurn.Target, token);
        var checkDisabledId = await desk.StartAsync(new("Check Session.cs Lazy<Task>", "local", choice, false, null, null, false));
        await FinishedAsync(desk, checkDisabledId, token);
        var disabledWire = transport.Requests[3].GetRawText();
        Expect(!disabledWire.Contains("Lazy<Task>", StringComparison.Ordinal) || !disabledWire.Contains("concurrent disposal", StringComparison.Ordinal),
            "Disabled fact memory entered model request.");
        Expect(disabledWire.Contains("PowerShell", StringComparison.Ordinal),
            "Enabled preference memory was omitted when sibling fact was disabled.");
        await desk.UpdateMemoryAsync(originId, savedFact.Id, new(Enabled: true), originTurn.Target, token);

        // 4. Conflict & sensitive-pattern flagging on a later turn.
        var conflictId = await desk.StartAsync(new("以后不要使用 PowerShell，并且构建测试改用 Debug。", "local", choice, false, null, null, false));
        await FinishedAsync(desk, conflictId, token);
        var conflictTurn = store.At(conflictId, 1);
        var conflictProposals = MemoryCandidates.Extract(conflictTurn, store.Memories(conflictId, conflictTurn.Target));
        Expect(conflictProposals.Candidates.Any(c => !c.ConflictsWith.IsEmpty && c.ConflictReason is not null),
            "Conflicting candidate was not flagged against existing memories.");
        Expect(conflictProposals.Candidates.Any(c => !c.SensitiveWarnings.IsEmpty) &&
            !MemoryCandidates.DetectSensitive("Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature123456").IsEmpty &&
            !MemoryCandidates.DetectSensitive("-----BEGIN PRIVATE KEY-----").IsEmpty,
            "Sensitive credential patterns were not flagged.");

        // 5. Independent read/write toggles (UseMemories=false vs ProposeMemories=false).
        var firstCheckout = options.Workspaces.Find("local")!;
        var currentHarness = options.Providers.Harness(firstCheckout.Root, firstCheckout.Identity);
        options.Providers.SetHarness(currentHarness, project: new(UseMemories: false, ProposeMemories: true));
        var noReadId = await desk.StartAsync(new("Check Session.cs with memory read off", "local", choice, false, null, null, false));
        await FinishedAsync(desk, noReadId, token);
        var noReadTurn = store.At(noReadId, 1);
        Expect(!transport.Requests[5].GetRawText().Contains("concurrent disposal", StringComparison.Ordinal) &&
            !transport.Requests[5].GetRawText().Contains("PowerShell", StringComparison.Ordinal) &&
            noReadTurn.Settings.Single(s => s.Name == "useMemories").Value == "False" &&
            noReadTurn.Settings.Single(s => s.Name == "proposeMemories").Value == "True",
            "UseMemories=false still injected memories or altered ProposeMemories.");

        options.Providers.SetHarness(options.Providers.Harness(firstCheckout.Root, firstCheckout.Identity),
            project: new(UseMemories: true, ProposeMemories: false));
        var noWriteId = await desk.StartAsync(new("以后总是输出中文日志，说明 Session.cs 行为", "local", choice, false, null, null, false));
        await FinishedAsync(desk, noWriteId, token);
        var noWriteTurn = store.At(noWriteId, 1);
        Expect(transport.Requests[6].GetRawText().Contains("concurrent disposal", StringComparison.Ordinal) &&
            MemoryCandidates.Extract(noWriteTurn, [], proposeEnabled: true).Candidates.IsEmpty &&
            noWriteTurn.Settings.Single(s => s.Name == "proposeMemories").Value == "False",
            "ProposeMemories=false either blocked reading or still produced candidates.");
        options.Providers.SetHarness(options.Providers.Harness(firstCheckout.Root, firstCheckout.Identity), project: new());

        // 6. Relevance ranking beats recency when more than 8 memories exist.
        for (var i = 0; i < 8; i++)
            await desk.RememberAsync(originTurn, MemoryScope.Workspace, $"UNRELATED-FILLER-{i}: general note {i}", MemoryKind.Fact, [], token);
        var rankId = await desk.StartAsync(new("为什么 Session.cs 的 LocalWorkspaceSession 要用 Lazy<Task>？",
            "local", choice, false, null, null, false));
        await FinishedAsync(desk, rankId, token);
        var rankTurn = store.At(rankId, 1);
        var rankWire = transport.Requests[7].GetRawText();
        var rankMemParts = rankTurn.Result.Diagnostics!.Requests[0].Input!.Parts.Where(p => p.Source == InputSource.Memory).ToArray();
        Expect(rankWire.Contains("concurrent disposal", StringComparison.Ordinal) &&
            rankMemParts.Length == 8 && rankMemParts.Any(p => p.Location == originTurn.Location),
            "Relevant older memory did not outrank 8 newer unrelated memories within the 8-item cap.");

        // 7. Staleness on file change & branch change, while Preference stays current; re-verification clears staleness.
        File.WriteAllText(sessionFile, "public sealed class LocalWorkspaceSession { private Task? _closing; }\n");
        var assessed = await desk.EvaluateMemoriesAsync(originId, originTurn.Target, null, token);
        var factState = assessed.Single(a => a.Memory.Id == savedFact.Id);
        var prefState = assessed.Single(a => a.Memory.Id == savedPref.Id);
        Expect(factState.IsStale && factState.StaleReason!.Contains("Session.cs", StringComparison.Ordinal) &&
            !prefState.IsStale, "File edit did not mark linked Fact stale or wrongly invalidated durable Preference.");

        // Stale fact is skipped on an unrelated query, but recalled with STALE warning on a relevant query.
        var unrelatedStaleId = await desk.StartAsync(new("Check README formatting", "local", choice, false, null, null, false));
        await FinishedAsync(desk, unrelatedStaleId, token);
        Expect(!transport.Requests[8].GetRawText().Contains("concurrent disposal", StringComparison.Ordinal),
            "Unrelated stale fact wasted input budget.");

        var relevantStaleId = await desk.StartAsync(new("Verify Session.cs LocalWorkspaceSession shutdown", "local", choice, false, null, null, false));
        await FinishedAsync(desk, relevantStaleId, token);
        var staleWire = transport.Requests[9].GetRawText();
        var staleTurn = store.At(relevantStaleId, 1);
        Expect(staleWire.Contains("STALE", StringComparison.Ordinal) &&
            staleWire.Contains("concurrent disposal", StringComparison.Ordinal) &&
            staleTurn.Result.Diagnostics!.Requests[0].Input!.Parts.Any(p => p.Source == InputSource.Memory &&
                p.Note!.Contains("需复核", StringComparison.Ordinal) && p.Location == originTurn.Location),
            "Relevant stale fact did not include staleness verification notice or source jump metadata.");

        // Branch change marks Fact stale even when file hash is refreshed, while Preference stays current.
        await desk.UpdateMemoryAsync(originId, savedFact.Id, new(RefreshVerification: true), originTurn.Target, token);
        var afterReverify = await desk.EvaluateMemoriesAsync(originId, originTurn.Target, null, token);
        var freshFact = afterReverify.Single(a => a.Memory.Id == savedFact.Id);
        Expect(!freshFact.IsStale, "Re-verified fact remained stale.");
        var branchCheck = await MemoryEvaluator.EvaluateAsync(freshFact.Memory,
            originTurn.Target with { Branch = "other-branch" }, null, token);
        var prefBranchCheck = await MemoryEvaluator.EvaluateAsync(savedPref,
            originTurn.Target with { Branch = "other-branch" }, null, token);
        Expect(branchCheck.IsStale && branchCheck.StaleReason!.Contains("other-branch", StringComparison.Ordinal) &&
            !prefBranchCheck.IsStale, "Branch change did not invalidate Fact or wrongly invalidated Preference.");

        var reverifiedId = await desk.StartAsync(new("Verify Session.cs again", "local", choice, false, null, null, false));
        await FinishedAsync(desk, reverifiedId, token);
        Expect(!transport.Requests[10].GetRawText().Contains("STALE", StringComparison.Ordinal),
            "Re-verified fact still sent STALE warning.");

        // 8. Same-name directory isolation: copy-b/same-project must never see copy-a/same-project memories.
        var twinId = await desk.StartAsync(new("Inspect Session.cs LocalWorkspaceSession", "twin", choice, false, null, null, false));
        await FinishedAsync(desk, twinId, token);
        var twinWire = transport.Requests[11].GetRawText();
        Expect(!twinWire.Contains("concurrent disposal", StringComparison.Ordinal) &&
            !twinWire.Contains("PowerShell", StringComparison.Ordinal),
            "Workspace memory leaked to a sibling directory with the same folder name.");
    }

    internal static async Task ConversationCli(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var path = files.Settings;
        var options = await ConfigureLocalAsync(files, token);
        File.WriteAllText(Path.Combine(files.First, "guide.txt"), "alpha🚀beta\n");
        var service = new ResponseFixture(
            ToolStream("read-1", "read_file", """{"path":"guide.txt"}"""),
            Answer("leftRIGHT"),
            Answer("quoted"),
            Answer("same-and-tool"));
        using var http = new HttpClient(service);
        var cli = new AskCommand(http);
        using var trace = new StringWriter();
        async Task<string> Run(params string[] args)
        {
            using var output = new StringWriter();
            var code = await cli.RunAsync(args, output, trace, token);
            Expect(code == 0, $"Unexpected CLI rejection: {trace}");
            return output.ToString().Trim();
        }
        string[] settings = ["--settings", path];
        await Run(["ask", .. settings, "--root", files.First, "seed"]);
        var origin = options.Home.Store.Latest().Single();
        var id = origin.ConversationId.ToString();
        Expect(await Run(["history", .. settings, id]) == await Run(["history", id, .. settings]),
            "History settings placement changed the result.");
        foreach (var invalid in new string[][]
        {
            ["history", id, "--settings"],
            ["history", .. settings, id, .. settings],
            ["history", id, "--settings", "--unknown"],
            ["history", "invalid-id", .. settings]
        })
        {
            using var rejected = new StringWriter();
            Expect(await cli.RunAsync(invalid, rejected, trace, token) == 2 && rejected.ToString().Length == 0,
                "History accepted malformed settings or ID.");
        }
        var note = await Run(["remember", id, "1", "conversation", "private-note", "--kind", "preference", "--path", "guide.txt", .. settings]);
        var list = await Run(["memories", id, .. settings]);
        Expect(list.Contains(note, StringComparison.Ordinal) && list.Contains("Preference", StringComparison.Ordinal), "Missing note or kind.");
        using (var disabledDoc = JsonDocument.Parse(await Run(["memory", id, note, "--disable", "--text", "edited-note", "--kind", "fact", .. settings])))
        {
            Expect(!disabledDoc.RootElement.GetProperty("enabled").GetBoolean() &&
                disabledDoc.RootElement.GetProperty("text").GetString() == "edited-note" &&
                disabledDoc.RootElement.GetProperty("kind").GetString() == "Fact", "CLI memory update failed.");
        }
        using (var enabledDoc = JsonDocument.Parse(await Run(["memory", id, note, "--enable", .. settings])))
            Expect(enabledDoc.RootElement.GetProperty("enabled").GetBoolean(), "CLI memory re-enable failed.");
        using (var candDoc = JsonDocument.Parse(await Run(["memories", id, "--candidates", .. settings])))
            Expect(candDoc.RootElement.GetProperty("candidates").ValueKind == JsonValueKind.Array, "CLI candidates output malformed.");
        var fork = await Run(["fork", id, "1", .. settings]);
        Expect(await Run(["memories", fork, .. settings]) == "[]", "Private notes passed to CLI fork.");
        await Run(["forget", id, note, .. settings]);
        Expect(await Run(["memories", id, .. settings]) == "[]", "Failed to forget note.");
        await Run(["ask", .. settings, "--root", files.First, "--quote", $"{id}:1:answer:5-9", "different"]);
        var sent = service.Requests[2].GetRawText();
        Expect(sent.Contains("RIGHT", StringComparison.Ordinal) &&
            !sent.Contains("leftRIGHT", StringComparison.Ordinal), "CLI quote sent extra data.");

        // Same-conversation answer + tool-receipt quote via CLI.
        await Run(["ask", .. settings, "--root", files.First, "--resume", id,
            "--quote", $"{id}:1:answer:5-9", "--quote", $"{id}:1:tool:read-1:6-11", "check-tool"]);
        var toolTexts = service.Requests[3].GetProperty("input").EnumerateArray()
            .Where(item => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            .SelectMany(item => item.GetProperty("content").EnumerateArray())
            .Where(part => part.TryGetProperty("text", out _))
            .Select(part => part.GetProperty("text").GetString() ?? "")
            .ToArray();
        Expect(service.Requests.Count == 4 &&
            toolTexts.Any(t => t.Contains("RIGHT", StringComparison.Ordinal)) &&
            toolTexts.Any(t => t.Contains("🚀beta", StringComparison.Ordinal)),
            "CLI same-conversation or tool quote failed.");

        // Offline CLI rename, pin, archive, restore, search and export.
        using (var renamedDoc = JsonDocument.Parse(await Run(["rename", id, "CLI 命名", .. settings])))
            Expect(renamedDoc.RootElement.GetProperty("title").GetString() == "CLI 命名", "CLI rename failed.");
        using (var pinnedDoc = JsonDocument.Parse(await Run(["pin", id, .. settings])))
            Expect(pinnedDoc.RootElement.GetProperty("pinned").GetBoolean(), "CLI pin failed.");
        using (var archivedDoc = JsonDocument.Parse(await Run(["archive", id, .. settings])))
            Expect(archivedDoc.RootElement.GetProperty("archived").GetBoolean(), "CLI archive failed.");
        using (var searchDoc = JsonDocument.Parse(await Run(["search", "🚀beta", "--conversation", id, .. settings])))
        {
            var hits = searchDoc.RootElement.GetProperty("hits").EnumerateArray().ToArray();
            Expect(hits.Any(h => h.GetProperty("segment").GetProperty("kind").GetString() == "ToolResult" &&
                h.GetProperty("segment").GetProperty("callId").GetString() == "read-1"), "CLI search missed tool result.");
        }
        var exportedMd = await Run(["export", id, "--format", "markdown", .. settings]);
        var exportedJsonl = await Run(["export", id, "--format", "jsonl", .. settings]);
        var jsonlLines = exportedJsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        using (var headerDoc = JsonDocument.Parse(jsonlLines[0]))
        using (var turnDoc = JsonDocument.Parse(jsonlLines[1]))
        {
            Expect(exportedMd.Contains("# CLI 命名", StringComparison.Ordinal) &&
                exportedMd.Contains("🚀beta", StringComparison.Ordinal) &&
                headerDoc.RootElement.GetProperty("type").GetString() == "conversation" &&
                headerDoc.RootElement.GetProperty("title").GetString() == "CLI 命名" &&
                turnDoc.RootElement.GetProperty("tools")[0].GetProperty("output").GetString()!.Contains("🚀beta", StringComparison.Ordinal),
                "CLI export failed.");
        }
        using (var restoredDoc = JsonDocument.Parse(await Run(["restore", id, .. settings])))
            Expect(!restoredDoc.RootElement.GetProperty("archived").GetBoolean(), "CLI restore failed.");
        using (var unpinnedDoc = JsonDocument.Parse(await Run(["unpin", id, .. settings])))
            Expect(!unpinnedDoc.RootElement.GetProperty("pinned").GetBoolean(), "CLI unpin failed.");
        using var clearedDoc = JsonDocument.Parse(await Run(["rename", id, "--clear", .. settings]));
        Expect(clearedDoc.RootElement.GetProperty("title").ValueKind == JsonValueKind.Null, "CLI clear title failed.");

        // Exercise the real Formlight.Agent.Cli executable entrypoint (Program.cs) for every offline subcommand.
        var cliDll = typeof(AskCommand).Assembly.Location;
        async Task<(int Code, string Out, string Err)> Exec(params string[] args)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(cliDll);
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            var output = await Process.RunAndCaptureTextAsync(start, token);
            return (output.ExitStatus.ExitCode, output.StandardOutput.Trim(), output.StandardError.Trim());
        }
        var procNote = await Run(["remember", id, "1", "conversation", "entry-note", .. settings]);
        foreach (var (label, cliArgs) in new (string, string[])[]
        {
            ("history-prefix", ["history", .. settings, id]),
            ("history-suffix", ["history", id, .. settings]),
            ("memory", ["memory", id, procNote, "--disable", .. settings]),
            ("rename", ["rename", id, "入口命名", .. settings]),
            ("pin", ["pin", id, .. settings]),
            ("archive", ["archive", id, .. settings]),
            ("search", ["search", "🚀beta", "--conversation", id, .. settings]),
            ("export-md", ["export", id, "--format", "markdown", .. settings]),
            ("export", ["export", id, "--format", "jsonl", .. settings]),
            ("restore", ["restore", id, .. settings]),
            ("unpin", ["unpin", id, .. settings])
        })
        {
            var (code, stdout, stderr) = await Exec(cliArgs);
            Expect(code == 0 && stdout.Length > 0, $"CLI entrypoint failed for {label} (code={code}): {stderr}");
            if (label == "export-md")
            {
                Expect(stdout.Contains("# 入口命名", StringComparison.Ordinal) &&
                    stdout.Contains("🚀beta", StringComparison.Ordinal) &&
                    !stdout.Contains("??", StringComparison.Ordinal),
                    $"Redirected CLI stdout corrupted UTF-8 markdown: {stdout[..Math.Min(160, stdout.Length)]}");
            }
        }
        var (btwBadCode, _, btwBadErr) = await Exec(["ask", .. settings, "--record", "/btw 编码检查"]);
        Expect(btwBadCode == 1 && btwBadErr.Contains("单独发送 /btw", StringComparison.Ordinal) &&
            !btwBadErr.Contains("??", StringComparison.Ordinal),
            $"Redirected CLI stderr corrupted UTF-8 error (code={btwBadCode}): {btwBadErr}");
        var (badCode, _, badErr) = await Exec("not-a-command");
        Expect(badCode == 2 && badErr.Contains("Usage", StringComparison.Ordinal),
            $"Unknown CLI command should exit 2 with Usage, got {badCode}: {badErr}");
    }

    internal static async Task HistoryReceiptCli(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        const string evidence = "历史证据 needle";
        var step = 0;
        var transport = new ResponseFixture
        {
            Respond = body => step++ switch
            {
                0 => Answer(evidence),
                1 => ToolStream("find", "search_history", """{"query":"needle"}"""),
                2 => ReadHit(body),
                3 => Answer("Recovered history."),
                _ => throw new InvalidOperationException("Unexpected request.")
            }
        };

        static string ReadHit(JsonElement body)
        {
            var root = JsonElement.Parse(LastOutput(body.GetProperty("input")));
            var data = root.TryGetProperty("data", out var wrapped) ? wrapped : root;
            var hit = data.GetProperty("hits").EnumerateArray().Single();
            return ToolStream("read", "read_history", JsonSerializer.Serialize(new { id = hit.GetProperty("id") }));
        }

        using var http = new HttpClient(transport);
        var cli = new AskCommand(http);
        using var output = new StringWriter();
        using var trace = new StringWriter();
        string[] args = ["ask", "--settings", files.Settings, "--root", files.First];
        Expect(await cli.RunAsync([.. args, "seed"], output, trace, token) == 0, "Could not seed history.");
        output.GetStringBuilder().Clear();
        var code = await cli.RunAsync([.. args, "recover"], output, trace, token);
        Expect(code == 0 && output.ToString().Contains("Recovered history.", StringComparison.Ordinal),
            $"CLI history retrieval failed: {trace}");
        var turn = options.Home.Store.Latest().Single(t => t.ConversationId != options.Home.Store.Latest()
            .Single(s => s.Prompt == "seed").ConversationId);
        var receipts = options.Home.Store.Recent(turn.ConversationId).Single().Result.Steps
            .SelectMany(s => s.Exchanges).ToArray();
        Expect(receipts.Length == 2 && receipts.All(r => r.Result.Status == ToolStatus.Completed &&
            r.Result.OutputId is null && JsonElement.Parse(r.Result.Content).TryGetProperty("data", out _)),
            "History retrieval must return a standard receipt without registering a pageable output.");
        Expect(ToolReceiptText.ExtractReceipt(receipts[1], 1).Text == evidence,
            "Saved history receipt did not expose its original text.");
        Expect(receipts.All(r => r.Result.Content.Contains("历史证据", StringComparison.Ordinal)) &&
            LastOutput(transport.Requests[2].GetProperty("input")).Contains("历史证据", StringComparison.Ordinal) &&
            LastOutput(transport.Requests[3].GetProperty("input")).Contains("历史证据", StringComparison.Ordinal),
            "History lookup receipts escaped ordinary Chinese text.");
    }

    internal static async Task ModelHistory(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        var options = await ConfigureAsync(files.Settings, token, "--root", files.First, "--workspace", "other", files.Second);
        var choice = options.Providers.Choices().Single();
        var store = options.Home.Store;
        var step = 0;
        var transport = new ResponseFixture
        {
            Respond = body => step++ switch
            {
                0 => Answer("needle FOREIGN"),
                1 => Answer("needle SOURCE " + new string('x', 300) + " END-EVIDENCE"),
                2 => Answer("needle WITHDRAWN"),
                3 => Answer("needle OLD-SUMMARY"),
                4 => ToolStream("find", "search_history", """{"query":"needle"}"""),
                5 => ReadHit(body),
                6 => Answer("Recovered."),
                7 => Answer("New checkpoint"),
                8 => Answer("Done."),
                _ => throw new InvalidOperationException("Unexpected request.")
            }
        };

        static string ReadHit(JsonElement body)
        {
            var output = LastOutput(body.GetProperty("input"));
            var hit = JsonElement.Parse(output).GetProperty("data").GetProperty("hits").EnumerateArray().Single();
            Expect(hit.GetProperty("excerpt").GetString()!.Contains("SOURCE", StringComparison.Ordinal),
                "Wrong hit returned from model history.");
            return ToolStream("read", "read_history", JsonSerializer.Serialize(new { id = hit.GetProperty("id") }));
        }

        await using var desk = Open(options, transport, token);
        async Task<TurnRecord> Send(string prompt, TurnRecord? last = null, string project = "local")
        {
            var id = await desk.StartAsync(new(prompt, project, choice, false, last?.ConversationId, last?.TurnId, false));
            await FinishedAsync(desk, id, token);
            var turn = store.Recent(id).First();
            Expect(turn.Answer is not null, $"History turn failed: {turn.Result.Error}");
            return turn;
        }

        var other = await Send("Elsewhere", project: "other");
        var prior = await Send("Prior evidence");
        var hidden = await Send("HIDDEN-QUESTION");
        var compact = await Send("/compact", hidden);
        var thread = desk.Threads().Single(t => t.Id == hidden.ConversationId);
        var updated = desk.SelectHistory(thread, hidden.Location, HistoryChoice.Exclude);
        Reject(() => desk.SelectHistory(thread, hidden.Location, HistoryChoice.Auto));
        var scope = HistorySearchScope.ForModel(compact);
        Reject(() => store.ReadHistorySegment(new(other.Location, HistorySnippetKind.Answer), scope: scope));
        Reject(() => store.ReadHistorySegment(new(hidden.Location, HistorySnippetKind.Answer), scope: scope));
        var remote = HistorySearchScope.ForModel(compact with { Target = compact.Target with { DirectoryId = null } });
        Expect(remote.ConversationId == hidden.ConversationId && store.SearchHistory(new("needle", remote)).Hits.IsEmpty,
            "Remote retrieval widened to other conversations.");
        var recovered = await Send("PINNED-QUESTION", compact);
        Expect(transport.Requests[6].GetRawText().Contains("END-EVIDENCE", StringComparison.Ordinal),
            "Read did not recover the full excerpt source.");
        desk.SelectHistory(desk.Threads().Single(t => t.Id == updated.Id), recovered.Location, HistoryChoice.PinQuestion);
        var next = await Send("/compact", recovered);
        await Send("Continue.", next);
        foreach (var request in transport.Requests.Skip(4))
        {
            var wire = request.GetRawText();
            Expect(!wire.Contains("FOREIGN", StringComparison.Ordinal) && !wire.Contains("WITHDRAWN", StringComparison.Ordinal)
                && !wire.Contains("HIDDEN-QUESTION", StringComparison.Ordinal) && !wire.Contains("OLD-SUMMARY", StringComparison.Ordinal),
                "A removed turn, stale summary or foreign conversation crossed the transport.");
            Expect(wire.Contains("PINNED-QUESTION", StringComparison.Ordinal), "Lost pinned text across compaction.");
        }
        Expect(store.At(hidden.ConversationId, 1).Prompt == hidden.Prompt &&
            store.SearchHistory(new("WITHDRAWN")).Hits.Length > 0, "Model exclusion deleted the user's local history.");
        var fork = store.Fork(next.Location);
        var forkScope = HistorySearchScope.ForModel(fork) with { ConversationId = fork.ConversationId };
        Expect(store.SearchHistory(new("needle", forkScope)).Hits.IsEmpty, "Fork revived a hidden turn or stale checkpoint.");
        Expect(!store.AsideHistory(hidden.ConversationId, store.Recent(hidden.ConversationId))
            .Any(t => t.Location == hidden.Location || t.Location == compact.Location), "Excluded text entered /btw.");
        var old = new HistorySegmentKey(prior.Location, HistorySnippetKind.Answer);
        store.SelectHistory(prior.Location, 0, HistoryChoice.Exclude);
        Reject(() => store.ReadHistorySegment(old, scope: scope));
    }

    internal static async Task ManageAndSearch(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        var path = files.Settings;
        var chineseDir = Directory.CreateDirectory(Path.Combine(files.First, "示例 源码"));
        File.WriteAllText(Path.Combine(chineseDir.FullName, "核心.cs"), "public static class CoreApp { // 🚀 校验通过\n}\n");
        var options = await ConfigureAsync(path, token, "--root", files.First, "--workspace", "other", files.Second);
        var choice = options.Providers.Choices().Single();
        var store = options.Home.Store;

        var step = 0;
        var transport = new ResponseFixture
        {
            Respond = _ => step++ switch
            {
                0 => ToolStream("read-cn", "read_file", """{"path":"示例 源码/核心.cs"}"""),
                1 => Answer("已读取 `示例 源码/核心.cs`，包含 🚀 校验通过。"),
                2 => Answer("第二轮跟进完成。"),
                3 => ToolStream("bash-emoji", "bash", """{"command":"printf '🎯 第二个同名对话\\n'"}"""),
                4 => Answer("同名对话的另一份结果。"),
                5 => Answer("其他工作区讨论。"),
                6 => Answer("恢复后的续问结果。"),
                _ => throw new InvalidOperationException("Unexpected request.")
            }
        };

        Guid firstId, secondId, otherId;
        HistorySegmentKey deletedSegment;
        await using (var desk = Open(options, transport, token))
        {
            firstId = await desk.StartAsync(new("同名问题 · 核对入口", "local", choice, false, null, null, false));
            await FinishedAsync(desk, firstId, token);
            var firstTurn1 = store.At(firstId, 1);

            await desk.StartAsync(new("继续核对第二轮", "local", choice, false, firstId, firstTurn1.TurnId, false));
            await FinishedAsync(desk, firstId, token);

            secondId = await desk.StartAsync(new("同名问题 · 核对入口", "local", choice, false, null, null, false));
            await FinishedAsync(desk, secondId, token);

            otherId = await desk.StartAsync(new("独立工作区问题", "other", choice, false, null, null, false));
            await FinishedAsync(desk, otherId, token);

            // Separate display title from original prompt; simulate two tabs racing on MetadataVersion = 0.
            var tabAView = desk.Threads().Single(t => t.Id == firstId);
            var tabBView = tabAView;
            Expect(tabAView.CustomTitle is null && tabAView.PromptTitle == tabAView.Title, "Default title was not separated.");
            Reject(() => desk.Rename(tabAView, "   "));
            Reject(() => desk.Rename(tabAView, "bad\ntitle"));
            Reject(() => desk.Rename(tabAView, new string('x', ConversationMetadata.TitleLimit + 1)));

            var renamedA = desk.Rename(tabAView, "同名专题");
            Expect(renamedA.Title == "同名专题" && renamedA.CustomTitle == "同名专题" &&
                renamedA.PromptTitle == tabAView.PromptTitle && renamedA.MetadataVersion == 1,
                "Rename did not preserve original prompt title or advance version.");
            Reject(() => desk.Rename(tabBView, "旧标签改名"));
            var renamedSecond = desk.Rename(desk.Threads().Single(t => t.Id == secondId), "同名专题");
            Expect(renamedSecond.Title == "同名专题", "Same-title rename on second conversation failed.");

            // Pin firstId -> sorts ahead of newer unpinned active threads.
            var pinned = desk.SetPinned(renamedA, true);
            Expect(desk.Threads()[0].Id == firstId && pinned.Pinned, "Pinned thread did not sort first.");

            // Search across custom title, Chinese path, and emoji tool results with paging and scope filters.
            var titlePage = await desk.SearchHistoryAsync("同名专题", limit: 1, cancellationToken: token);
            Expect(titlePage.Hits.Length == 1 && titlePage.HasMore, "Search paging did not report HasMore.");
            var titlePage2 = await desk.SearchHistoryAsync("同名专题", offset: 1, limit: 10, cancellationToken: token);
            var matchedIds = titlePage.Hits.Concat(titlePage2.Hits).Select(h => h.Segment.Location.ConversationId).Distinct().ToArray();
            Expect(matchedIds.Contains(firstId) && matchedIds.Contains(secondId),
                "Same-title conversations were conflated in search.");

            var pathPage = await desk.SearchHistoryAsync("示例 源码/核心.cs", cancellationToken: token);
            Expect(pathPage.Hits.Any(h => h.Segment.Kind == HistorySnippetKind.FilePath && h.Segment.CallId == "read-cn" &&
                h.Path == "示例 源码/核心.cs"), "Chinese file path search hit missing call ID or path.");

            var emojiPage = await desk.SearchHistoryAsync("🚀 校验通过", cancellationToken: token);
            var toolHit = emojiPage.Hits.Single(h => h.Segment.Kind == HistorySnippetKind.ToolResult && h.Segment.CallId == "read-cn");
            Expect(ToolReceiptText.IsWellFormedUtf16(toolHit.Excerpt) && toolHit.ToolName == "read_file",
                "Emoji excerpt split a surrogate pair or missed tool name.");
            var fullSegment = desk.ReadHistorySegment(toolHit.Segment);
            Expect(fullSegment.Text.Contains("CoreApp", StringComparison.Ordinal) && fullSegment.TotalLength >= toolHit.Excerpt.Length,
                "On-demand segment read did not return full saved tool output.");

            var otherScoped = await desk.SearchHistoryAsync("核心.cs", projectId: "other", cancellationToken: token);
            Expect(otherScoped.Hits.IsEmpty, "Project scope leaked hits from another workspace.");

            var secondEmojiPage = await desk.SearchHistoryAsync("🎯 第二个同名对话", cancellationToken: token);
            deletedSegment = secondEmojiPage.Hits.Single(h => h.Segment.Kind == HistorySnippetKind.ToolResult).Segment;

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var threwCancel = false;
            try { _ = store.SearchHistory(new("核心.cs"), cancelled.Token); }
            catch (OperationCanceledException) { threwCancel = true; }
            Expect(threwCancel, "Search did not honor CancellationToken.");
        }

        // Restart host: verify custom titles, pins, and exact turn sequence numbers survived.
        var reloadedOptions = await Web.Hosting.WebOptions.LoadAsync(["--settings", path, "--root", files.First, "--workspace", "other", files.Second], token);
        await using var restarted = Open(reloadedOptions, transport, token);
        var afterRestart = restarted.Threads().Single(t => t.Id == firstId);
        Expect(afterRestart is { Title: "同名专题", CustomTitle: "同名专题", Pinned: true, Archived: false, MetadataVersion: 2 } &&
            restarted.Read(firstId, 10).Select(t => t.Sequence).SequenceEqual([1, 2]),
            "Metadata did not survive restart or altered turn sequence numbers.");

        // Archive -> blocks sending, excluded when IncludeArchived=false, sorted separately; Restore -> resumes & keeps custom title.
        var archived = restarted.SetArchived(afterRestart, true);
        Expect(archived.Archived && restarted.Threads()[^1].Id == firstId, "Archived thread did not move to archived ordering.");
        var activeOnly = await restarted.SearchHistoryAsync("示例 源码/核心.cs", includeArchived: false, cancellationToken: token);
        Expect(activeOnly.Hits.IsEmpty, "Archived thread leaked into active-only search.");
        var archiveBlocked = false;
        try { await restarted.StartAsync(new("blocked", "local", choice, false, firstId, archived.LastTurn, false)); }
        catch (InvalidDataException) { archiveBlocked = true; }
        Expect(archiveBlocked, "Archived conversation admitted a new turn.");

        var restored = restarted.SetArchived(archived, false);
        Expect(!restored.Archived && restored.Pinned && restored.Title == "同名专题",
            "Restore did not preserve pin state or custom title.");
        await restarted.StartAsync(new("恢复后续问", "local", choice, false, firstId, restored.LastTurn, false));
        await FinishedAsync(restarted, firstId, token);
        Expect(restarted.Threads().Single(t => t.Id == firstId).Title == "同名专题" &&
            restarted.Read(firstId, 10).Select(t => t.Sequence).SequenceEqual([1, 2, 3]),
            "New turn after restore overwrote custom title or altered sequence numbers.");

        // Stale MetadataVersion blocks Delete; Delete revokes search and invalidates old segment reads.
        var staleSecond = restarted.Threads().Single(t => t.Id == secondId);
        var updatedSecond = restarted.SetArchived(staleSecond, true);
        Reject(() => restarted.Delete(staleSecond));
        restarted.Delete(updatedSecond);
        var afterDeleteSearch = await restarted.SearchHistoryAsync("🎯 第二个同名对话", cancellationToken: token);
        Expect(afterDeleteSearch.Hits.IsEmpty, "Deleted conversation remained searchable.");
        Reject(() => restarted.ReadHistorySegment(deletedSegment));
        Reject(() => reloadedOptions.Home.Store.ReadHistorySegment(deletedSegment));
        Expect(restarted.Read(firstId, 10).Select(t => t.Sequence).SequenceEqual([1, 2, 3]),
            "Deleting sibling conversation affected remaining sequences.");

        // Corrupt thread-meta must block Delete safely without modifying or removing the file.
        var metaPath = Path.Combine(reloadedOptions.Conversations, otherId.ToString("N"), "thread-meta");
        File.WriteAllText(metaPath, "{corrupt");
        Reject(() => reloadedOptions.Home.Store.Delete(otherId, restarted.Threads().Single(t => t.Id == otherId).LastTurn));
        Expect(File.ReadAllText(metaPath) == "{corrupt", "Corrupt thread-meta was modified during rejected delete.");
    }

    internal static async Task ExportSafety(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var path = files.Settings;
        var chineseDir = Directory.CreateDirectory(Path.Combine(files.First, "示例 源码"));
        File.WriteAllText(Path.Combine(chineseDir.FullName, "导出样例.cs"), "```cs\n// 🚀 导出测试\n```\n");
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var transport = new ResponseFixture(
            ToolStream("read-export", "read_file", """{"path":"示例 源码/导出样例.cs"}"""),
            DiagnosticExportAnswer("已完成 `示例 源码/导出样例.cs` 的核对，结果正常 🚀。"));
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("请核对导出样例并录制", "local", choice, false, null, null, false, Record: true));
        await FinishedAsync(desk, id, token);

        var store = options.Home.Store;
        var turn = store.At(id, 1);
        Expect(turn.Result.Recording is not null &&
            turn.Result.Diagnostics?.Requests.LastOrDefault()?.Report?.Summary == "PRIVATE-SUMMARY-DO-NOT-EXPORT",
            "Fixture did not record private summary and recording.");
        store.Remember(turn.Location, MemoryScope.Conversation, "PRIVATE-NOTE-DO-NOT-EXPORT");
        desk.Rename(desk.Threads().Single(t => t.Id == id), "导出核对 · 🌿");

        var preview = desk.PreviewExport(id);
        Expect(preview is { Title: "导出核对 · 🌿", TurnCount: 1, ToolReceiptCount: 1 }, "Export preview counts mismatch.");

        var md = desk.ExportConversation(id, ExportFormat.Markdown);
        var jsonl = desk.ExportConversation(id, ExportFormat.Jsonl);
        Expect(md.FileName.EndsWith(".md", StringComparison.Ordinal) && jsonl.FileName.EndsWith(".jsonl", StringComparison.Ordinal),
            "Unexpected export filename extensions.");

        // Both formats preserve user-visible Chinese paths, emoji, and tool outputs with safe fences.
        Expect(md.Content.Contains("# 导出核对 · 🌿", StringComparison.Ordinal) &&
            md.Content.Contains("示例 源码/导出样例.cs", StringComparison.Ordinal) &&
            md.Content.Contains("🚀 导出测试", StringComparison.Ordinal) &&
            md.Content.Contains("````\n```cs", StringComparison.Ordinal),
            "Markdown export missed visible fields or broke backtick fences.");

        var lines = jsonl.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Expect(lines.Length == 2, $"Expected 1 header + 1 turn JSONL lines, got {lines.Length}.");
        using var headerDoc = JsonDocument.Parse(lines[0]);
        using var turnDoc = JsonDocument.Parse(lines[1]);
        Expect(headerDoc.RootElement.GetProperty("type").GetString() == "conversation" &&
            headerDoc.RootElement.GetProperty("title").GetString() == "导出核对 · 🌿" &&
            turnDoc.RootElement.GetProperty("type").GetString() == "turn" &&
            turnDoc.RootElement.GetProperty("tools")[0].GetProperty("output").GetString()!.Contains("🚀 导出测试", StringComparison.Ordinal),
            "JSONL export structure or UTF-8 content mismatch.");

        // Neither format leaks recordings, private reasoning, credentials, manual notes, or raw disk paths.
        foreach (var content in new[] { md.Content, jsonl.Content })
        {
            Expect(!content.Contains("PRIVATE-SUMMARY-DO-NOT-EXPORT", StringComparison.Ordinal) &&
                !content.Contains("ENCRYPTED-SECRET-DO-NOT-EXPORT", StringComparison.Ordinal) &&
                !content.Contains("PRIVATE-NOTE-DO-NOT-EXPORT", StringComparison.Ordinal) &&
                !content.Contains("recording", StringComparison.OrdinalIgnoreCase) &&
                !content.Contains(files.First, StringComparison.OrdinalIgnoreCase) &&
                !content.Contains("dummy-fixture", StringComparison.OrdinalIgnoreCase),
                "Export leaked forbidden internal, recording, private reasoning, or credential data.");
        }

        desk.Delete(desk.Threads().Single(t => t.Id == id), store.NotesForDeletion(id));
        Reject(() => desk.PreviewExport(id));
        Reject(() => desk.ExportConversation(id, ExportFormat.Markdown));
        Reject(() => desk.ExportConversation(id, ExportFormat.Jsonl));

        static string DiagnosticExportAnswer(string text)
        {
            var message = new
            {
                type = "message",
                id = "export-msg",
                role = "assistant",
                content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } }
            };
            var summary = new
            {
                type = "reasoning",
                id = "export-reasoning",
                encrypted_content = "ENCRYPTED-SECRET-DO-NOT-EXPORT",
                summary = new[] { new { type = "summary_text", text = "PRIVATE-SUMMARY-DO-NOT-EXPORT" } }
            };
            return Event(new { type = "response.output_text.delta", delta = text }) + Event(new
            {
                type = "response.completed",
                response = new
                {
                    status = "completed",
                    output = new object[] { summary, message },
                    usage = new { input_tokens = 120, output_tokens = 40, total_tokens = 160 }
                }
            });
        }
    }
}
