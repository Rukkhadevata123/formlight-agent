using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class CompactionChecks
{
    private static readonly WorkspaceBinding Target = new("test", "main", null, null, "local", "root");

    private static async Task<Guid> Seed(ConversationStore store, Guid? conversation = null, string? answer = null)
    {
        using var prior = store.Begin(Target, "Keep the parser deterministic.", resume: conversation);
        var id = prior.Snapshot.TurnId;
        Expect(prior.Steer(id, "Use invariant culture."), "Cannot seed a correction.");
        var model = new RecordingModel([new TextDelta(answer ?? "Use ParseExact."), new ResponseCompleted(new(50000, 123))]);
        await new AgentLoop(model, []).RunAsync(prior);
        return prior.Snapshot.ConversationId;
    }

    private static bool IsCheckpoint(JsonElement body)
    {
        return body.GetProperty("instructions").GetString()!.Contains("conversation checkpoint", StringComparison.Ordinal)
            && !body.TryGetProperty("tools", out _);
    }

    internal static async Task Manual()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        ConversationChecks.Reject(() => store.Begin(Target, "/compact"));
        Expect(ContextCheckpoint.Focus("/compactly") is null, "Mistook a normal prompt for a command.");
        var id = await Seed(store);
        var original = File.ReadAllBytes(Path.Combine(files.History, id.ToString("N"), "00000001.json"));
        var service = new ResponseFixture(Answer("Summary one."), Answer("Summary two."), Answer("Continued."));
        using var http = new HttpClient(service);
        var loop = new AgentLoop(Client(http, 8192), [new RecordingReader()], 4, record: true);
        for (var i = 0; i < 2; i++)
        {
            using var manual = store.Begin(Target, "/compact Keep tests and paths", resume: id);
            var result = await loop.RunAsync(manual);
            Expect(result is { Status: TurnStatus.Completed, RequestNumber: 1, Steps: [{ Compaction.Manual: true }] }
                && result.Steps[0].Compaction!.FirstTurn == 1 && result.Steps[0].Compaction!.ThroughTurn == i + 1 && result.TotalUsage() == (23, 7) &&
                result.Recording!.Requests[0].Replay(result.Steps[0]) == "Matched", $"No manual summary: {result.Error}");
            var body = service.Requests[i];
            var input = body.GetProperty("input").GetRawText();
            Expect(IsCheckpoint(body) && input.Contains("Keep tests and paths", StringComparison.Ordinal) &&
                input.Contains("Use invariant culture", StringComparison.Ordinal) &&
                (i == 0 || input.Contains("Summary one.", StringComparison.Ordinal)), "Wrong summary scope.");
        }
        var restarted = new ConversationStore(files.History);
        using var next = restarted.Begin(Target, "Continue.", resume: id);
        var follow = await loop.RunAsync(next);
        var sent = service.Requests[^1].GetProperty("input").GetRawText();
        Expect(follow.Status == TurnStatus.Completed && sent.Contains("Summary two.", StringComparison.Ordinal) &&
            !sent.Contains("Summary one.", StringComparison.Ordinal) && sent.Contains("Use ParseExact.", StringComparison.Ordinal) &&
            sent.Contains("Use invariant culture.", StringComparison.Ordinal) && !sent.Contains("/compact", StringComparison.Ordinal) &&
            original.SequenceEqual(File.ReadAllBytes(Path.Combine(files.History, id.ToString("N"), "00000001.json"))),
            "Summary was lost, duplicated or replaced raw history.");

        var narrow = await Seed(store, answer: "EARLY_CONSTRAINT");
        await Seed(store, narrow, "MIDDLE_EVIDENCE");
        await Seed(store, narrow, "LATEST_TURN " + string.Concat(Enumerable.Repeat(" word", 6000)));
        var probe = new ResponseFixture(Answer("Latest only."), Answer("Continuing."));
        using var small = new HttpClient(probe);
        TurnResult limited;
        using (var compact = store.Begin(Target, "/compact", resume: narrow))
            limited = await new AgentLoop(Client(small, 4096), []).RunAsync(compact);
        var actual = probe.Requests.Single().GetProperty("input").GetRawText();
        Expect(actual.Contains("LATEST_TURN", StringComparison.Ordinal) &&
            !actual.Contains("EARLY_CONSTRAINT", StringComparison.Ordinal) && !actual.Contains("MIDDLE_EVIDENCE", StringComparison.Ordinal) &&
            limited.Steps.Single().Compaction is { FirstTurn: 3, ThroughTurn: 3, HistoryShortened: true },
            "Checkpoint included turns absent from the summary input.");
        using var resume = restarted.Begin(Target, "Continue.", resume: narrow);
        await new AgentLoop(Client(small, 8192), []).RunAsync(resume);
        var continued = probe.Requests[1].GetProperty("input").GetRawText();
        Expect(continued.Contains("Latest only.", StringComparison.Ordinal) &&
            continued.Contains("before turn 3 were omitted", StringComparison.Ordinal), "Missing history gap after restart.");
    }

    internal static async Task Automatic()
    {
        // At a fixed 8192-token threshold, both 4096 and 16000-token profiles would behave incorrectly.
        Expect(!ContextCheckpoint.Due(3276, 4096) && ContextCheckpoint.Due(3277, 4096)
            && !ContextCheckpoint.Due(8192, 16000), "Expected an 80% per-input threshold.");
        foreach (var limit in new[] { 4096, 16000 })
        {
            using var files = new WorkspaceFixture();
            var store = new ConversationStore(files.History);
            var id = await Seed(store, answer: string.Concat(Enumerable.Repeat(" a", 1600)));
            await Seed(store, id, string.Concat(Enumerable.Repeat(" b", 1600)));
            store.SelectHistory(store.At(id, 1).Location, 0, HistoryChoice.PinQuestion);
            using var turn = store.Begin(Target, "Continue with the parser.", resume: id);
            var service = new ResponseFixture(Answer("Short checkpoint."), Answer("Done."))
            {
                BeforeResponse = (n, _) =>
                {
                    if (limit == 4096 && n == 0)
                        Expect(turn.Steer(turn.Snapshot.TurnId, "Keep the old entry point."), "Cannot steer during compression.");
                    return Task.CompletedTask;
                }
            };
            using var http = new HttpClient(service);
            var result = await new AgentLoop(Client(http, limit), [new RecordingReader()], 4).RunAsync(turn);
            Expect(result.Status == TurnStatus.Completed, $"Automatic: {result.Error}");
            Expect(service.Requests.All(r => r.GetProperty("input").GetRawText().Contains("Pinned turn 1", StringComparison.Ordinal)),
                "Pinned prompt was dropped on compaction or restart.");
            if (limit == 16000)
            {
                Expect(service.Requests.Count == 1 && !IsCheckpoint(service.Requests[0]),
                    "Cumulative billed usage triggered a summary.");
                continue;
            }
            var sent = service.Requests[^1].GetProperty("input").GetRawText();
            var checkpoint = result.Steps[0].Compaction;
            Expect(result.RequestNumber == 2 && IsCheckpoint(service.Requests[0]) &&
                checkpoint is { Manual: false, ThroughTurn: 2, ThroughStep: 0, BeforeTokens: >= 3277 }
                && result.Diagnostics!.Requests[1].Input!.EstimatedTokens < checkpoint.BeforeTokens &&
                sent.Contains("Short checkpoint.", StringComparison.Ordinal) && sent.Contains("Keep the old entry point.", StringComparison.Ordinal)
                && sent.Contains("Continue with the parser.", StringComparison.Ordinal),
                $"Missed threshold, correction or resume. First input {result.Diagnostics!.Requests[0].Input!.EstimatedTokens}, " +
                $"history {result.Diagnostics.Requests[0].Input!.Parts.FirstOrDefault(p => p.Source == InputSource.History)?.Note}.");
            Console.WriteLine($"PASS automatic compression at {checkpoint!.BeforeTokens}/{limit}, resumed at {result.Diagnostics!.Requests[1].Input!.EstimatedTokens}");
        }
    }

    internal static async Task HistoricalLogBudget(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        const string head = "LOG-HEAD-ERROR";
        const string tail = "LOG-TAIL-RESULT";
        const string middle = "LOG-MIDDLE-OMITTED";
        var padding = new string('x', 32768);
        var log = head + "\n" + padding + middle + padding + "\n" + tail;
        File.WriteAllText(Path.Combine(files.First, "large.log"), log);
        var store = new ConversationStore(files.History);
        var transport = new ResponseFixture(
            ToolStream("log", "bash", """{"command":"cat large.log","verify":true}"""),
            Answer("Captured."),
            Answer("Continued."),
            Answer("Compacted."));
        using var http = new HttpClient(transport);
        var loop = new AgentLoop(Client(http, 272000), WorkspaceTools.Create(session), 4);
        Guid id;
        using (var seed = store.Begin(session.Target, "Read the build log."))
        {
            id = seed.Snapshot.ConversationId;
            var result = await loop.RunAsync(seed, token);
            var receipt = result.Steps[0].Exchanges.Single();
            Expect(result.Status == TurnStatus.Completed && ToolReceiptText.ExtractReceipt(receipt, 0).Text.Contains(log, StringComparison.Ordinal),
                "Fixture did not persist the complete build log.");
        }
        var path = Path.Combine(files.History, id.ToString("N"), "00000001.json");
        var saved = File.ReadAllBytes(path);
        foreach (var prompt in new[] { "Continue.", "/compact Keep the log evidence" })
        {
            using var next = store.Begin(session.Target, prompt, resume: id);
            var result = await loop.RunAsync(next, token);
            Expect(result.Status == TurnStatus.Completed, $"History projection failed: {result.Error}");
            var input = transport.Requests[^1].GetProperty("input");
            var wire = input.GetRawText();
            Expect(wire.Contains(head, StringComparison.Ordinal) && wire.Contains(tail, StringComparison.Ordinal) &&
                !wire.Contains(middle, StringComparison.Ordinal) && wire.Contains("history receipt omitted", StringComparison.Ordinal) &&
                !wire.Contains(new string('x', 8192), StringComparison.Ordinal),
                $"Cross-turn log was not bounded with head/tail evidence for {prompt}.");
            var history = input.EnumerateArray().Where(item => item.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.Array).SelectMany(item => item.GetProperty("content").EnumerateArray())
                .Where(part => part.TryGetProperty("text", out _)).Select(part => part.GetProperty("text").GetString()!)
                .Single(text => text.StartsWith("Historical records", StringComparison.Ordinal));
            var from = history.LastIndexOf("bash Completed", history.IndexOf(head, StringComparison.Ordinal), StringComparison.Ordinal);
            var to = history.IndexOf(tail, StringComparison.Ordinal) + tail.Length + 1;
            Expect(from >= 0 && to - from <= 8192 && ToolReceiptText.IsWellFormedUtf16(history),
                "The decoded projected receipt exceeded its UTF-16 budget or split a character.");
            if (prompt.StartsWith("/compact", StringComparison.Ordinal))
                Expect(result.Steps.Single().Compaction is { HistoryShortened: true }, "Compaction lost the shortened-history flag.");
        }
        Expect(saved.SequenceEqual(File.ReadAllBytes(path)), "History projection modified the original receipt.");
    }

    internal static async Task HistoricalTurnReceiptBudget(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);

        var log = new System.Text.StringBuilder("VERIFIED-HEAD\n");
        for (var line = 0; line < 130; line++)
            log.Append("head ").Append(line).Append(" preamble_").Append(line % 97).Append(" status=ok value=").Append(line * 13).AppendLine();
        var offsets = new int[8];
        for (var page = 0; page < offsets.Length; page++)
        {
            offsets[page] = log.Length;
            log.Append("PAGE-").Append(page).AppendLine("-MARKER");
            for (var line = 0; line < 130; line++)
                log.Append("row ").Append(page).Append('-').Append(line).Append(" unit_").Append((page * 131 + line) % 97).Append(" status=ok value=").Append(page * 1000 + line * 17).AppendLine();
        }
        for (var line = 0; line < 130; line++)
            log.Append("tail ").Append(line).Append(" epilogue_").Append(line % 97).Append(" status=ok value=").Append(line * 19).AppendLine();
        log.AppendLine("VERIFIED-TAIL");
        File.WriteAllText(Path.Combine(files.First, "paged.log"), log.ToString());
        File.WriteAllText(Path.Combine(files.First, "small-a.txt"), "SMALL-A-CONTENT\n");
        File.WriteAllText(Path.Combine(files.First, "small-b.txt"), "SMALL-B-CONTENT\n");

        var store = new ConversationStore(files.History);
        var call = 0;
        var outputId = Guid.Empty;
        var transport = new ResponseFixture
        {
            Respond = body => call++ switch
            {
                0 => ToolStream("run-log", "bash", """{"command":"cat paged.log","verify":true}"""),
                1 => PageReads(body),
                2 => Answer("Paged through build log."),
                3 => Answer("Continued."),
                4 => Answer("Compacted."),
                5 => SmallReads(),
                6 => Answer("Read both small files."),
                7 => Answer("Small compacted."),
                _ => throw new InvalidOperationException($"Unexpected request {call}.")
            }
        };

        string PageReads(JsonElement body)
        {
            outputId = JsonElement.Parse(LastOutput(body.GetProperty("input"))).GetProperty("callId").GetGuid();
            var pages = offsets.Select((offset, i) => Function($"p{i}", "read_output",
                JsonSerializer.Serialize(new { output_id = outputId, field = "stdout", offset, length = 7000 }))).ToArray();
            return string.Concat(pages.Select((item, i) => Start(i, $"p{i}", "read_output") + Finish(i, item))) + Completed(pages);
        }

        static string SmallReads()
        {
            var r1 = Function("s1", "read_file", """{"path":"small-a.txt"}""");
            var r2 = Function("s2", "read_file", """{"path":"small-b.txt"}""");
            return Start(0, "s1", "read_file") + Finish(0, r1) + Start(1, "s2", "read_file") + Finish(1, r2) + Completed(r1, r2);
        }
        using var http = new HttpClient(transport);
        var loop = new AgentLoop(Client(http, 128000), WorkspaceTools.Create(session), 6);

        Guid heavyId;
        using (var seed = store.Begin(session.Target, "Inspect paged.log."))
        {
            heavyId = seed.Snapshot.ConversationId;
            var seeded = await loop.RunAsync(seed, token);
            Expect(seeded.Status == TurnStatus.Completed && seeded.Steps[1].Exchanges.Length == 8,
                $"Heavy seed failed: {seeded.Error}");
        }
        foreach (var prompt in new[] { "Continue.", "/compact Keep verified evidence" })
        {
            using var next = store.Begin(session.Target, prompt, resume: heavyId);
            var result = await loop.RunAsync(next, token);
            Expect(result.Status == TurnStatus.Completed, $"Follow-up failed: {result.Error}");
            var historyPart = result.Diagnostics!.Requests.Single().Input!.Parts.Single(p => p.Source == InputSource.History);
            var wire = transport.Requests[^1].GetProperty("input").GetRawText();
            Expect(historyPart.Tokens <= 7000 &&
                wire.Contains("VERIFIED-HEAD", StringComparison.Ordinal) &&
                wire.Contains("PAGE-7-MARKER", StringComparison.Ordinal) &&
                !wire.Contains("PAGE-0-MARKER", StringComparison.Ordinal) &&
                !historyPart.Note!.Contains("9/9", StringComparison.Ordinal),
                $"Single turn with 9 receipts was not bounded ({historyPart.Tokens} tokens, note={historyPart.Note}).");
            if (prompt.StartsWith("/compact", StringComparison.Ordinal))
                Expect(result.Steps.Single().Compaction is { HistoryShortened: true }, "Compaction missed shortened flag.");
        }

        // Contrast: a turn with two small receipts stays well within the per-turn cap and keeps every receipt.
        Guid lightId;
        using (var light = store.Begin(session.Target, "Read both small files."))
        {
            lightId = light.Snapshot.ConversationId;
            Expect((await loop.RunAsync(light, token)).Status == TurnStatus.Completed, "Light seed failed.");
        }
        using (var lightCompact = store.Begin(session.Target, "/compact Keep small files", resume: lightId))
        {
            var result = await loop.RunAsync(lightCompact, token);
            var historyPart = result.Diagnostics!.Requests.Single().Input!.Parts.Single(p => p.Source == InputSource.History);
            var wire = transport.Requests[^1].GetProperty("input").GetRawText();
            Expect(result.Status == TurnStatus.Completed &&
                wire.Contains("SMALL-A-CONTENT", StringComparison.Ordinal) &&
                wire.Contains("SMALL-B-CONTENT", StringComparison.Ordinal) &&
                historyPart.Note!.Contains("2/2", StringComparison.Ordinal) &&
                result.Steps.Single().Compaction is { HistoryShortened: false },
                $"Small turn receipts were unexpectedly trimmed ({historyPart.Note}).");
        }
    }

    internal static async Task RebuildEvidence(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var padding = string.Concat(Enumerable.Repeat(" word", 370));
        foreach (var path in new[] { "early", "recent" })
            File.WriteAllText(Path.Combine(files.First, path), $"{padding}\n{path}-MARKER\n{padding}");
        var store = new ConversationStore(files.History);
        var check = Function("b", "bash", """{"command":"exit 17","verify":true}""");
        var second = ToolStream("c", "read_file", """{"path":"recent"}""");
        const int window = 8192;
        var trimAt = 0;
        foreach (var mode in new[] { "natural", "final", "trim", "search", "auto", "manual" })
        {
            var trim = mode is "trim" or "search";
            var tool = mode == "search" ? "search_text" : "read_file";
            var read = Function("a", tool, mode == "search" ? """{"query":".+","regex":true,"glob":"early"}""" : """{"path":"early"}""");
            var first = Start(0, "a", tool) + Finish(0, read) + Start(1, "b", "bash") + Finish(1, check) + Completed(read, check);
            var policy = new HarnessPolicy(CompactAtPercent: trim ? trimAt : mode == "auto" ? 15 : 80,
                ToolBatchTokens: 900, ToolItemTokens: 850);
            using var turn = store.Begin(session.Target, "Check both files.", policy: policy);
            var service = new ResponseFixture(first, second, Answer("Pending work."), Answer("Done."));
            using var http = new HttpClient(service);
            var loop = new AgentLoop(Client(http, window), WorkspaceTools.Create(session), mode == "final" ? 3 : 4);
            loop.Progress += (number, _) =>
            {
                var state = turn.Snapshot;
                if (number != 2 || !state.Instructions.IsEmpty ||
                    state.Result.Steps is not [_, { Exchanges: [{ Result.Status: ToolStatus.Completed }] }])
                {
                    return;
                }
                Expect(turn.Steer(state.TurnId, "Only report failures."), "Correction refused.");
                if (mode == "manual")
                    Expect(turn.Steer(state.TurnId, "/compact Keep locations"), "Missing focus.");
            };
            var result = await loop.RunAsync(turn, token);
            var summary = mode is "auto" or "manual";
            Expect(result.Status == TurnStatus.Completed && service.Requests.Count == (summary ? 4 : 3) &&
                IsCheckpoint(service.Requests[2]) == summary, $"{mode}: wrong request count or checkpoint. {result.Error}");

            var last = service.Requests[^1];
            var input = last.GetProperty("input");
            var text = input.GetRawText();
            var older = text.Contains("early-MARKER", StringComparison.Ordinal);
            var recent = text.Contains("recent-MARKER", StringComparison.Ordinal);
            var sizes = result.Diagnostics!.Requests.Select(r => r.Input!.EstimatedTokens);
            // Anchor the threshold to the actual schema cost. Removing ~200 tokens from the older read should suffice.
            if (mode == "natural")
                trimAt = (sizes.Last() - 200) * 100 / window;
            Console.WriteLine($"{mode}: input {string.Join('/', sizes)}, early={older}, recent={recent}, requests={service.Requests.Count}");
            Expect(recent && older == !trim && text.Contains("Only report failures.", StringComparison.Ordinal),
                $"{mode}: missing source or correction.");
            if (mode == "natural" || trim)
            {
                var outputs = input.EnumerateArray().Where(i => i.TryGetProperty("output", out _)).ToArray();
                Expect(last.TryGetProperty("tools", out _) && outputs.Select(i => i.GetProperty("call_id").GetString())
                    .SequenceEqual(["a", "b", "c"]) &&
                    JsonElement.Parse(outputs[1].GetProperty("output").GetString()!).GetProperty("data").GetProperty("exitCode").GetInt32() == 17 &&
                    text.Contains("contextTruncated", StringComparison.Ordinal) == trim,
                    $"{mode}: broken call pairing or missing exit code.");
                continue;
            }
            var evidence = string.Join('\n', input.EnumerateArray().Select(i => i.GetProperty("content")[0].GetProperty("text").GetString()));
            Expect(!last.TryGetProperty("tools", out _) && evidence.Contains("\"exitCode\":17", StringComparison.Ordinal),
                $"{mode}: missing failure in detached synthesis.");
            if (summary)
            {
                Expect(text.Contains("Pending work.", StringComparison.Ordinal) &&
                    result.Steps[2].Compaction!.Facts.Contains("\"exitCode\":17", StringComparison.Ordinal) &&
                    (mode != "manual" || service.Requests[2].GetRawText().Contains("Keep locations", StringComparison.Ordinal)),
                    $"{mode}: missing task, focus or checkpoint facts.");
            }
        }
    }

    internal static async Task Interruptions()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var id = await Seed(store);
        var reader = new RecordingReader();
        ConversationTurn? active = null;
        var delta = Event(new { type = "response.output_text.delta", delta = "unconfirmed summary" });
        var service = new ResponseFixture(Answer("Saved."), ToolStream("forbidden", "read_file", """{"path":"first"}"""),
            delta, Answer("Cancelled."), Answer("OK."))
        {
            BeforeResponse = (number, _) =>
            {
                if (number == 3)
                    Expect(active!.Cancel(active.Snapshot.TurnId), "Cannot cancel compaction.");
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(service);
        var loop = new AgentLoop(Client(http, 8192), [reader]);
        foreach (var expected in new[] { TurnStatus.Completed, TurnStatus.InvalidResponse, TurnStatus.Interrupted, TurnStatus.Cancelled })
        {
            using var turn = store.Begin(Target, "/compact", resume: id);
            active = turn;
            var result = await loop.RunAsync(turn);
            Expect(result.Status == expected && (expected == TurnStatus.Completed || result.Steps.IsEmpty),
                $"Expected {expected}, got {result.Status}.");
        }
        using var next = store.Begin(Target, "Continue.", resume: id);
        await loop.RunAsync(next);
        var text = service.Requests[^1].GetProperty("input").GetRawText();
        Expect(reader.Started.Count == 0 && text.Contains("Saved.", StringComparison.Ordinal) &&
            !text.Contains("unconfirmed summary", StringComparison.Ordinal) && !text.Contains("Cancelled.", StringComparison.Ordinal),
            "An incomplete summary was installed or invoked a tool.");
    }

    internal static async Task Overflow()
    {
        using var files = new WorkspaceFixture();
        var store = new ConversationStore(files.History);
        var id = await Seed(store, answer: string.Concat(Enumerable.Repeat(" a", 1700)));
        await Seed(store, id, string.Concat(Enumerable.Repeat(" b", 1700)));
        var service = new ResponseFixture(Answer(string.Concat(Enumerable.Repeat(" 大", 1900))));
        using var http = new HttpClient(service);
        using var turn = store.Begin(Target, string.Concat(Enumerable.Repeat(" c", 2300)), resume: id);
        var result = await new AgentLoop(Client(http, 4096), []).RunAsync(turn);
        Expect(result is { Status: TurnStatus.InvalidResponse, RequestNumber: 2, Steps: [{ Compaction.Manual: false }] } &&
            service.Requests.Count == 1 && IsCheckpoint(service.Requests[0]) && result.Error!.Contains("4096", StringComparison.Ordinal),
            "An oversized rebuilt input reached the provider or caused another compression.");
    }

    internal static async Task RetainedBatch(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(session.Target, "Edit.", editing: true);
        var decl = "*** Begin Patch\n*** Add File: edited.txt\n+fixed\n*** End Patch";
        var reads = Enumerable.Range(0, 6).Select(i => Function($"r{i}", "read_file", """{"path":"guide.txt"}""")).ToArray();
        var stream = string.Concat(reads.Select((read, i) => Start(i, $"r{i}") + Finish(i, read))) + Completed(reads);
        var calls = 0;
        var preview = Guid.Empty;
        var service = new ResponseFixture
        {
            Respond = body =>
            {
                var input = body.GetProperty("input");
                switch (++calls)
                {
                    case 1:
                        return ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch = decl }));
                    case 2:
                        preview = JsonElement.Parse(LastOutput(input)).GetProperty("callId").GetGuid();
                        return stream;
                    case 3:
                        return Answer("Original preview still pending.");
                    case 4:
                        return ToolStream("commit", "commit_patch", Commit(preview));
                    default:
                        return Answer("Done.");
                }
            }
        };
        var requested = false;
        using var http = new HttpClient(service);
        var loop = new AgentLoop(Client(http, 16000), WorkspaceTools.Create(session, true), 5);
        loop.Progress += (number, _) =>
        {
            if (number == 2 && !requested && turn.Snapshot.Result.Steps.LastOrDefault()?.Exchanges.LastOrDefault()?.Result.Status == ToolStatus.Completed
                && turn.Snapshot.Result.Steps.Length == 2)
            {
                requested = turn.Steer(turn.Snapshot.TurnId, "/compact Keep edited.txt");
            }
        };
        var result = await loop.RunAsync(turn, token);
        Expect(result is { Status: TurnStatus.Completed, RequestNumber: 5, Evidence.Commits: 1 } &&
            result.Steps[2].Compaction is { ThroughStep: 1, Manual: true } && IsCheckpoint(service.Requests[2]) &&
            File.ReadAllText(Path.Combine(files.First, "edited.txt")) == "fixed\n", $"Lost a live preview: {result.Error}");
        var resumed = service.Requests[3].GetProperty("input");
        var ids = resumed.EnumerateArray().Where(i => i.TryGetProperty("call_id", out _)).Select(i => i.GetProperty("call_id").GetString());
        var expected = Enumerable.Range(0, 6).Select(i => $"r{i}").ToArray();
        Expect(ids.SequenceEqual(expected.Concat(expected)) && resumed.GetRawText().Contains(preview.ToString(), StringComparison.Ordinal)
            && !resumed.GetRawText().Contains("*** Begin Patch", StringComparison.Ordinal) &&
            service.Requests[^1].GetRawText().Contains("Committed", StringComparison.Ordinal), "Broken pairs after compaction.");
    }
}
