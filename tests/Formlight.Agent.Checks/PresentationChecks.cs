using Formlight.Agent.Core;
using Formlight.Agent.Web.Components.Composition;
using Formlight.Agent.Web.Components.Transcript;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;

namespace Formlight.Agent.Checks;

internal static class PresentationChecks
{
    internal static Task HistoryReceiptDisplay()
    {
        const string hits = """{"hits":[{"id":"example","excerpt":"needle"}],"nextOffset":null}""";
        const string page = """{"source":"prior:1","start":0,"end":6,"total":6,"content":"needle"}""";
        var exchanges = new List<ToolExchange>();
        foreach (var (name, args, body) in new[]
        {
            ("search_history", """{"query":"needle"}""", hits),
            ("read_history", """{"id":"example"}""", page)
        })
        {
            exchanges.Add(new(new("legacy", name, args), new(ToolStatus.Completed, body)));
            var wrapped = $$"""{"callId":"11111111-1111-1111-1111-111111111111","outcome":"Completed","cleanup":"NotStarted","data":{{body}}}""";
            exchanges.Add(new(new("new", name, args), new(ToolStatus.Completed, wrapped)));
        }
        var record = Record(new(TurnStatus.Completed, 1, [new("", [.. exchanges])]));
        var calls = new TurnDetails(record).Calls;
        Expect(calls.Length == 4 && calls.All(c => !c.Attention && c.Output?.Contains("needle", StringComparison.Ordinal) == true),
            "History display lost a legacy or current receipt.");
        Expect(calls[0].CallId is null && calls[1].CallId.HasValue &&
            calls[2].Output == "needle" && calls[3].Output == "needle" &&
            ToolReceiptText.ExtractReceipt(exchanges[2], 2).Text == page &&
            ToolReceiptText.ExtractReceipt(exchanges[3], 3).Text == "needle",
            "History page text or receipt identity was lost.");
        return Task.CompletedTask;
    }

    internal static Task UsageCoverage()
    {
        var first = new TokenUsage(5, 7);
        var partial = new PartialAnswer("draft", Usage: new(23, 29));
        var result = new TurnResult(TurnStatus.Interrupted, 3,
            [new("one", [], new(100, 200)), new("two", [])], Partial: partial)
        {
            Diagnostics = new(6, [new() { Usage = first }, new(), new()])
        };
        var view = new TurnDetails(Record(result));
        Expect(view.Usage is null && view.Tokens.ReportCount == 2 &&
            view.LastReport is (3, { Input: 23, Output: 29 }) && result.Reports().SequenceEqual([first, partial.Usage!]),
            "A missing report became a zero, or a diagnostic was double counted.");
        var full = result with { Diagnostics = new(6, [new() { Usage = first }, new() { Usage = new(11, 13) }, new()]) };
        Expect(full.TotalUsage() == (39L, 49L) && new TurnDetails(Record(full)).Usage == full.TotalUsage(),
            "Partial and accepted steps produced different totals for history and display.");
        return Task.CompletedTask;
    }

    internal static Task DraftDelivery()
    {
        var drafts = new ComposerDrafts();
        var turn = Record(new(TurnStatus.Interrupted, 1, []));
        var key = ("local", (Guid?)turn.ConversationId);
        var sealedTurn = new ActiveView(turn, "", false, false, true, null);
        drafts[key] = drafts[key] with { Message = new("  /btw  问题 🌅 ") };
        var question = drafts[key].Message;
        Expect(question.QuestionLength == 5 && ReferenceEquals(question, drafts[key].Message) &&
            Decide(question, sealedTurn, review: true) is { CanSend: true, Remaining: 4091 }, "Aside inherited main turn restrictions.");
        drafts[key] = drafts[key] with { Message = new("continue") };
        Expect(Decide(drafts[key].Message, sealedTurn).Reason == DeliveryBlock.Finishing &&
            Decide(drafts[key].Message, sealedTurn, queue: true).CanSend, "Finish and queue shared a disabled state.");
        Expect(Decide(new("/btw "), null).Reason == DeliveryBlock.Empty &&
            Decide(new("/compact focus"), null).Reason == DeliveryBlock.MissingConversation &&
            Decide(new("write"), null, review: true).Reason == DeliveryBlock.ReviewRequired,
            "An unavailable delivery mode was enabled.");
        var excessive = Decide(new(new string('a', 8193)), sealedTurn, queue: true);
        Expect(excessive is { CanSend: false, Blocked: false, Remaining: -1 }, "Over-limit shortcut must retain the draft.");
        var quote = new ConversationQuote(new(turn.ConversationId, turn.TurnId, 1), QuoteKind.Prompt, 0, "sample");
        var toolQuote = new ConversationQuote(new(turn.ConversationId, turn.TurnId, 1), QuoteKind.ToolResult, 0, "out", "call-1", "bash", 0);
        Expect(toolQuote.Label.Contains("工具 bash (call-1)", StringComparison.Ordinal), "Tool quote label omitted tool identity.");
        var submitted = drafts[key] with
        {
            Mode = DraftMode.Review,
            Scope = "commit",
            Reference = " HEAD ",
            Attachments = new([], [], [quote])
        };
        drafts[key] = submitted;
        Expect(submitted.Target == new ReviewTarget(Commit: "HEAD") && drafts[("other", key.Item2)] == ComposerDraft.Empty,
            "Review reference changed or crossed workspaces.");
        drafts[key] = submitted with { Reference = "abcd" };
        drafts.Sent(key, submitted);
        Expect(drafts[key].Target == new ReviewTarget(Commit: "abcd") && drafts[key].Attachments.IsEmpty,
            "An older submission cleared a newer draft or left a sent attachment.");
        drafts.Sent(key, drafts[key]);
        Expect(drafts[key] == ComposerDraft.Empty, "Successful review leaked its settings into the next turn.");
        var branch = new ReviewTarget(Branch: "main");
        var continuation = ComposerDraft.Empty with { Message = new("继续", turn.TurnId) };
        Expect(continuation.Restore("check logs", null) is null,
            "Merging into a continuation could discard its implicit review scope.");
        var restored = drafts[key].Restore("check", branch)!;
        Expect(restored.Target == branch && restored.Restore("again", branch)?.Message.Text == "check\n\nagain" &&
            restored.Restore("unrelated", null) is null && submitted.Restore("branch", branch) is null &&
            drafts[key].Restore("commit", submitted.Target)?.Target == submitted.Target,
            "Recovered a review into a different scope or changed the comparison.");
        drafts[key] = submitted with { Mode = DraftMode.Edit };
        Expect(drafts[key].Restore("review", branch) is null && drafts[key].Restore("ask", null) is null &&
            ComposerDraft.Empty.Restore("edit", null, editing: true)?.Mode == DraftMode.Edit,
            "Restore changed the intended tool permissions.");
        Expect(drafts[key].Target is null, "An edit retained review tools.");
        drafts.Clear(key);
        Expect(drafts[key].Message == DraftText.Empty && Utf16Text.Shorten("a🌅b", 2) == "a…" &&
            Utf16Text.SuffixStart("a🌅b", 2) == 3, "Stale draft or split UTF-16 pair.");
        return Task.CompletedTask;

        static DeliveryState Decide(DraftText text, ActiveView? active, bool queue = false, bool review = false)
        {
            return DeliveryState.Evaluate(text, active, queue, hasConversation: active is not null,
                busy: false, attachmentBlocked: false, reviewRequired: review);
        }
    }

    internal static async Task EarlierHistory(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var choice = options.Providers.Choices().Single();
        var responses = Enumerable.Range(1, 15).Select(n => ResponseFixture.Answer($"reply-{n}")).ToArray();
        var fixture = new ResponseFixture(responses);
        await using var desk = Open(options, fixture, token);
        var id = await desk.StartAsync(new("turn-1", "local", choice, false, null, null, false, Record: true));
        await FinishedAsync(desk, id, token);
        var first = desk.Threads().Single();
        for (var n = 2; n <= 15; n++)
        {
            await desk.StartAsync(new($"turn-{n}", "local", choice, false, id, desk.Threads().Single().LastTurn, false));
            await FinishedAsync(desk, id, token);
        }
        var current = desk.Threads().Single();
        Expect(desk.Read(id, 12).Select(t => t.Sequence).SequenceEqual(Enumerable.Range(4, 12)),
            "Default page size did not return the newest 12 turns.");
        Expect(desk.ReadEarlier(first, 4, 2) is null && desk.ReadEarlier(current, 4, 1) is [{ Sequence: 3 }] &&
            desk.ReadEarlier(current, 4, 12) is [{ Sequence: 1, Result.Recording: not null }, { Sequence: 2 }, { Sequence: 3 }],
            "Earlier history duplicated, reordered or crossed a new turn.");

        // Cross-page jump target in turn 2 must load turns 2..15 without altering turn sequence numbers.
        var jumped = desk.ReadThrough(id, targetSequence: 2, minimumCount: 12);
        Expect(jumped.Select(t => t.Sequence).SequenceEqual(Enumerable.Range(2, 14)),
            "Cross-page ReadThrough did not cover the older jump target.");

        // Renaming advances MetadataVersion/Revision and invalidates stale earlier-page snapshots.
        var renamed = desk.Rename(current, "分页跳转测试");
        Expect(desk.ReadEarlier(current, 4, 2) is null &&
            desk.ReadEarlier(renamed, 4, 2) is [{ Sequence: 2 }, { Sequence: 3 }],
            "Stale thread metadata was accepted by ReadEarlier.");

        desk.DeleteRecording(id, first.LastTurn);
        Expect(desk.ReadEarlier(renamed, 4, 3) is null &&
            desk.ReadEarlier(desk.Threads().Single(), 2, 2) is [{ Sequence: 1, Result.Recording: null }],
            "Deleted recording stayed in a stale page.");
        desk.Delete(desk.Threads().Single());
        Expect(desk.ReadEarlier(renamed, 4, 12) is null && desk.ReadThrough(id, 1, 12).Length == 0,
            "Deleted thread admitted a stale page or cross-page read.");
    }

    internal static Task ToolGroupTiming()
    {
        static ToolDisplay MakeCall(string id, string name, string args, long ms)
        {
            return new(new(new(id, name, args), new(ToolStatus.Completed, "ok")) { DurationMs = ms }, id, false, 0);
        }

        // Uniform 8x100ms verifies two 4-way waves instead of a single max.
        var eightReads = Enumerable.Range(0, 8).Select(i => MakeCall($"r{i}", "read_file", """{"path":"a.cs"}""", 100)).ToArray();
        var uniformWave = ToolGroup.Collect(eightReads).Single();
        Expect(uniformWave.ParallelReadWave && uniformWave.DurationMs == 200,
            $"Expected 2 waves of 4x100ms = 200ms, got {uniformWave.DurationMs}.");

        // Non-uniform durations distinguish wave width 4 (100 + 90 = 190ms) from width 5 (100 + 20 = 120ms).
        long[] uneven = [10, 20, 30, 100, 90, 20, 10, 10];
        var unevenReads = uneven.Select((ms, i) => MakeCall($"u{i}", "read_file", """{"path":"a.cs"}""", ms)).ToArray();
        var unevenWave = ToolGroup.Collect(unevenReads).Single();
        Expect(unevenWave.ParallelReadWave && unevenWave.DurationMs == 190,
            $"Expected 4-wide wave sum 100+90=190ms, got {unevenWave.DurationMs}.");

        // Single parallel wave reports its max; sequential bash group sums durations.
        var threeReads = new[]
        {
            MakeCall("a", "read_file", """{"path":"a.cs"}""", 40),
            MakeCall("b", "read_file", """{"path":"b.cs"}""", 120),
            MakeCall("c", "read_file", """{"path":"c.cs"}""", 80)
        };
        Expect(ToolGroup.Collect(threeReads).Single().DurationMs == 120,
            "Single parallel wave should report max duration.");

        var threeBash = new[]
        {
            MakeCall("b1", "bash", """{"command":"echo 1"}""", 40),
            MakeCall("b2", "bash", """{"command":"echo 2"}""", 120),
            MakeCall("b3", "bash", """{"command":"echo 3"}""", 80)
        };
        var bashGroup = ToolGroup.Collect(threeBash).Single();
        Expect(!bashGroup.ParallelReadWave && bashGroup.DurationMs == 240,
            $"Sequential bash group should sum durations (240ms), got {bashGroup.DurationMs}.");
        return Task.CompletedTask;
    }

    internal static Task DiffLineNumbers()
    {
        const string cppAndMarkdownDiff = """
            --- a/counter.cpp
            +++ b/counter.cpp
            @@ -1,2 +1,3 @@
             int counter = 0;
            ----
            +++counter;
            +return counter;
            --- a/next.md
            +++ b/next.md
            @@ -1 +1 @@
            -old
            +new
            """;
        var parsed = DiffParser.Parse(cppAndMarkdownDiff);
        Expect(parsed[0] is { Kind: "meta", Gutter: "" } && parsed[1] is { Kind: "meta", Gutter: "" },
            "File headers before hunk should be meta.");
        Expect(parsed[4] is { Kind: "removed", Gutter: "  2    ", Text: "----" },
            $"Deleted Markdown rule inside hunk misparsed: {parsed[4]}");
        Expect(parsed[5] is { Kind: "added", Gutter: "      2", Text: "+++counter;" },
            $"Added ++counter inside hunk misparsed: {parsed[5]}");
        Expect(parsed[6] is { Kind: "added", Gutter: "      3", Text: "+return counter;" },
            $"Line number after +++counter broke: {parsed[6]}");
        Expect(parsed[7] is { Kind: "meta", Gutter: "" } && parsed[8] is { Kind: "meta", Gutter: "" },
            $"Second file headers after hunk finished were not meta: {parsed[7]}, {parsed[8]}");
        Expect(parsed[10] is { Kind: "removed", Gutter: "  1    " } && parsed[11] is { Kind: "added", Gutter: "      1" },
            $"Omitted hunk count (@@ -1 +1 @@) misparsed: {parsed[10]}, {parsed[11]}");
        return Task.CompletedTask;
    }

    private static TurnRecord Record(TurnResult result)
    {
        return new(Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UnixEpoch,
            new("local", "main", null, null, "local"), "Review", false, null, [], result);
    }
}
