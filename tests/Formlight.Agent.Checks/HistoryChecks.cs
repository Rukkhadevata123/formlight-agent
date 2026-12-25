using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class HistoryChecks
{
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
                2 => ReadHistoryHit(body),
                3 => Answer("Recovered history."),
                _ => throw new InvalidOperationException("Unexpected request.")
            }
        };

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
                5 => ReadHistoryHit(body, expectedExcerpt: "SOURCE"),
                6 => Answer("Recovered."),
                7 => Answer("New checkpoint"),
                8 => Answer("Done."),
                _ => throw new InvalidOperationException("Unexpected request.")
            }
        };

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

    private static string ReadHistoryHit(JsonElement body, string? expectedExcerpt = null)
    {
        var root = JsonElement.Parse(LastOutput(body.GetProperty("input")));
        var data = root.TryGetProperty("data", out var wrapped) ? wrapped : root;
        var hit = data.GetProperty("hits").EnumerateArray().Single();
        if (expectedExcerpt is not null)
        {
            Expect(hit.GetProperty("excerpt").GetString()!.Contains(expectedExcerpt, StringComparison.Ordinal),
                "Wrong hit returned from model history.");
        }
        return ToolStream("read", "read_history", JsonSerializer.Serialize(new { id = hit.GetProperty("id") }));
    }
}
