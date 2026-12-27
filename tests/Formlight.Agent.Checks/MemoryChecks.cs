using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class MemoryChecks
{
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
        Expect(MemoryCandidates.Extract(originTurn with { Planning = true }, []).Candidates.IsEmpty &&
            MemoryCandidates.Extract(originTurn with { AutomaticJob = Guid.NewGuid() }, []).Candidates.IsEmpty,
            "Planning or automatic job continuation produced candidate memories.");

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
}
