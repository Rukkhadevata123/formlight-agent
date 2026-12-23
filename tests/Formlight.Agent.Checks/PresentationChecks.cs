using Formlight.Agent.Core;
using Formlight.Agent.Web.Components.Composition;
using Formlight.Agent.Web.Components.Transcript;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;

namespace Formlight.Agent.Checks;

internal static class PresentationChecks
{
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
        var quote = new ConversationQuote(new(turn.ConversationId, turn.TurnId, 1), false, 0, "sample");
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
        var fixture = new ResponseFixture(ResponseFixture.Answer("one"), ResponseFixture.Answer("two"), ResponseFixture.Answer("three"));
        await using var desk = Open(options, fixture, token);
        var id = await desk.StartAsync(new("first", "local", choice, false, null, null, false, Record: true));
        await FinishedAsync(desk, id, token);
        var first = desk.Threads().Single();
        foreach (var text in new[] { "second", "third" })
        {
            await desk.StartAsync(new(text, "local", choice, false, id, desk.Threads().Single().LastTurn, false));
            await FinishedAsync(desk, id, token);
        }
        var current = desk.Threads().Single();
        Expect(desk.ReadEarlier(first, 3, 2) is null && desk.ReadEarlier(current, 3, 1) is [{ Sequence: 2 }] &&
            desk.ReadEarlier(current, 3, 12) is [{ Sequence: 1, Result.Recording: not null }, { Sequence: 2 }],
            "Earlier history duplicated, reordered or crossed a new turn.");
        desk.DeleteRecording(id, first.LastTurn);
        Expect(desk.ReadEarlier(current, 3, 2) is null &&
            desk.ReadEarlier(desk.Threads().Single(), 2, 2) is [{ Sequence: 1, Result.Recording: null }],
            "Deleted recording stayed in a stale page.");
        desk.Delete(desk.Threads().Single());
        Expect(desk.ReadEarlier(current, 3, 12) is null, "Deleted thread admitted a stale page.");
    }

    private static TurnRecord Record(TurnResult result)
    {
        return new(Guid.NewGuid(), Guid.NewGuid(), 1, DateTimeOffset.UnixEpoch,
            new("local", "main", null, null, "local"), "Review", false, null, [], result);
    }
}
