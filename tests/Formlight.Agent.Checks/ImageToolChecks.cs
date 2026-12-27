using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Components.Transcript;
using Formlight.Execution;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;
using ReadResult = Formlight.Execution.ReadResult;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ImageToolChecks
{
    private const string PngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    private const string JpegBase64 =
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBT/wAARCAACAAMDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDF+O/gHwxZ/FzxLDB4c0mCFLgKkcdjEqqNi8ABeKKKK/ujgv8A5JjLP+vFH/03E/Yct/3Gh/gj+SP/2Q==";

    private const string WebpLosslessBase64 =
        "UklGRhoAAABXRUJQVlA4TA0AAAAvAAAAEAcQERGIiP4HAA==";

    internal static async Task ReadImageFlow(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        var png = Convert.FromBase64String(PngBase64);
        var jpeg = Convert.FromBase64String(JpegBase64);
        var webp = Convert.FromBase64String(WebpLosslessBase64);

        File.WriteAllBytes(Path.Combine(files.First, "before.png"), png);
        File.WriteAllBytes(Path.Combine(files.First, "after.jpg"), jpeg);
        File.WriteAllBytes(Path.Combine(files.First, "chart.webp"), webp);
        File.WriteAllBytes(Path.Combine(files.First, ".env.png"), png);

        var options = await ConfigureAsync(files.Settings, token, "--root", files.First);
        var registry = options.Providers;

        // 1. Pure text models must never receive the read_image tool schema.
        var textOnlyService = new ResponseFixture(Answer("Text only."));
        await using (var textDesk = Open(options, textOnlyService, token))
        {
            var textChoice = registry.Choices().Single();
            var id = await textDesk.StartAsync(new("inspect", "local", textChoice, false, null, null, false));
            await FinishedAsync(textDesk, id, token);
            var toolNames = textOnlyService.Requests.Single().GetProperty("tools").EnumerateArray()
                .Select(t => t.GetProperty("name").GetString()).ToArray();
            Expect(!toolNames.Contains("read_image", StringComparer.Ordinal),
                "Text-only model received read_image tool.");
        }

        // 2. Vision-capable models get read_image, receive Option A multimodal function_call_output,
        //    record the real tool name, allow model history search of metadata, and release bytes after consumption.
        registry.ConfigureModel(registry.Choices().Single(), "test", "", null, settings: new(new(InputModalities: "text,image")));
        registry.SetLimits(registry.Choices().Single(), 16000, 1024, new(), 6, null);

        var service = new ResponseFixture(
            ToolBatch(
                ("img1", "read_image", """{"path":"before.png"}"""),
                ("img2", "read_image", """{"path":"after.jpg"}"""),
                ("txt1", "read_file", """{"path":"guide.txt"}""")),
            ToolStream("txt2", "read_file", """{"path":"notes.txt"}"""),
            Answer("Compared before.png and after.jpg."),
            ToolStream("hist1", "search_history", """{"query":"before.png"}"""),
            Answer("Found before.png in history."));

        await using var desk = Open(options, service, token);
        var choice = registry.Choices().Single();
        var conversationId = await desk.StartAsync(new("compare renders", "local", choice, false, null, null, false, Record: true));
        await FinishedAsync(desk, conversationId, token);

        var turn = desk.Read(conversationId, 1).Single();
        Expect(turn.Result.Status == TurnStatus.Completed && service.Requests.Count == 3,
            $"ReadImage turn failed: {turn.Result.Error}");

        var firstTools = service.Requests[0].GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).ToArray();
        Expect(firstTools.Contains("read_image", StringComparer.Ordinal),
            "Vision model did not receive read_image tool.");

        // Request 2 must carry both images directly inside function_call_output arrays (Option A) without \u002B escaping.
        var req2Raw = service.Requests[1].GetRawText();
        var req2Inputs = service.Requests[1].GetProperty("input").EnumerateArray().ToArray();
        var img1Out = req2Inputs.Single(i => i.GetProperty("type").ValueEquals("function_call_output") &&
            i.TryGetProperty("call_id", out var id) && id.ValueEquals("img1"));
        var img2Out = req2Inputs.Single(i => i.GetProperty("type").ValueEquals("function_call_output") &&
            i.TryGetProperty("call_id", out var id) && id.ValueEquals("img2"));
        Expect(img1Out.GetProperty("output").ValueKind == JsonValueKind.Array &&
            img1Out.GetProperty("output")[1].GetProperty("type").ValueEquals("input_image") &&
            img1Out.GetProperty("output")[1].GetProperty("image_url").ValueEquals("data:image/png;base64," + PngBase64) &&
            img1Out.GetProperty("output")[1].GetProperty("detail").ValueEquals("auto") &&
            !req2Raw.Contains("\\u002B", StringComparison.Ordinal),
            "Request 2 did not encode clean Option A PNG function_call_output.");
        Expect(img2Out.GetProperty("output")[1].GetProperty("image_url").ValueEquals("data:image/jpeg;base64," + JpegBase64),
            "Request 2 did not encode real JPEG inside Option A function_call_output.");
        Expect(!req2Inputs.Any(i => i.TryGetProperty("role", out var r) && r.ValueEquals("user") &&
            i.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array &&
            c.EnumerateArray().Any(p => p.TryGetProperty("type", out var t) && t.ValueEquals("input_image"))),
            "Option A should not inject extra synthetic user-role image messages.");

        // Request 3 continuation must drop the raw base64 image payloads while preserving call_id pairing.
        var req3Raw = service.Requests[2].GetRawText();
        var req3Inputs = service.Requests[2].GetProperty("input").EnumerateArray().ToArray();
        var req3Img1 = req3Inputs.Single(i => i.GetProperty("type").ValueEquals("function_call_output") &&
            i.TryGetProperty("call_id", out var id) && id.ValueEquals("img1"));
        Expect(!req3Raw.Contains(PngBase64, StringComparison.Ordinal) &&
            !req3Raw.Contains(JpegBase64, StringComparison.Ordinal) &&
            req3Img1.GetProperty("output").ValueKind == JsonValueKind.String,
            "Continuation re-uploaded raw image bytes after the model already consumed them.");

        // Budget must price images visually, recording must preserve tool name "read_image" and omit raw bytes.
        var req2Parts = turn.Result.Diagnostics!.Requests[1].Input!.Parts
            .Where(p => p.Source == InputSource.Evidence && p.Note?.Contains("按像素估算", StringComparison.Ordinal) == true)
            .ToArray();
        Expect(req2Parts.Length == 2 && req2Parts.All(p => p.Tokens is > 130 and < 400),
            "Image tool outputs were not priced with pixel-based visual token estimates.");

        var recordedTools = turn.Result.Recording!.Requests[0].Events
            .Where(e => e.Action == StreamAction.Open)
            .Select(e => e.Tool)
            .ToArray();
        Expect(recordedTools.Count(t => t == "read_image") == 2 && !recordedTools.Contains("unknown", StringComparer.Ordinal),
            $"TurnRecorder did not record read_image tool name: {string.Join(", ", recordedTools)}");

        var saved = JsonSerializer.Serialize(turn);
        Expect(!saved.Contains(PngBase64, StringComparison.Ordinal) && !saved.Contains(JpegBase64, StringComparison.Ordinal) &&
            turn.Result.Steps.SelectMany(s => s.Exchanges).All(e => e.Result.Image is null),
            "Raw image bytes leaked into persistence, recording or retained TurnResult steps.");

        var receipts = ToolReceiptText.EnumerateReceipts(turn);
        Expect(receipts.Any(r => r.ToolName == "read_image" && r.Summary == "before.png" &&
            r.Text.Contains("image/png", StringComparison.Ordinal) && r.Text.Contains("1 × 1", StringComparison.Ordinal)),
            "Saved tool receipt did not format readable image metadata.");

        // Verify UI presentation and parallel read grouping.
        var displays = turn.Result.Steps[0].Exchanges.Select((e, i) => new ToolDisplay(e, $"call-{i}", false, i)).ToArray();
        Expect(displays[0].Icon == "image" && displays[0].Label == "before.png" &&
            displays[0].Status == "1 × 1 · 1 KiB" && displays[0].Output!.Contains("SHA-256:", StringComparison.Ordinal),
            "ToolDisplay did not render read_image icon and metadata.");
        var groups = ToolGroup.Collect(displays).ToArray();
        Expect(groups.Length == 1 && groups[0].ParallelReadWave && groups[0].Items.Count == 3,
            "read_image did not group into the parallel read wave with read_file.");
        var imageOnlyGroups = ToolGroup.Collect(displays[..2]).ToArray();
        Expect(imageOnlyGroups.Length == 1 && imageOnlyGroups[0].Title == "查看图片 · 2 次",
            $"Unexpected homogeneous read_image group title: {imageOnlyGroups[0].Title}");

        // Next turn must not carry raw image bytes, while model search_history can find read_image metadata.
        await desk.StartAsync(new("follow up", "local", choice, false, conversationId, turn.TurnId, false));
        await FinishedAsync(desk, conversationId, token);
        var turn2 = desk.Read(conversationId, 1).Single();
        var turn2Raw = service.Requests[3].GetRawText();
        var historyReply = turn2.Result.Steps[0].Exchanges[0].Result.Content;
        Expect(!turn2Raw.Contains(PngBase64, StringComparison.Ordinal) && !turn2Raw.Contains(JpegBase64, StringComparison.Ordinal) &&
            turn2Raw.Contains("before.png", StringComparison.Ordinal) &&
            historyReply.Contains("before.png", StringComparison.Ordinal) &&
            historyReply.Contains("read_image", StringComparison.Ordinal) &&
            !historyReply.Contains(PngBase64, StringComparison.Ordinal),
            "Historical turn leaked raw image bytes or model search_history missed read_image metadata.");

        // 3. Invalid format, protected path and missing file rejections must actually reach Execution
        //    (tested in their own batch, not masked by the 4-image batch limit), and read_output cannot page read_image.
        var rejectionService = new ResponseFixture(
            ToolBatch(
                ("bad1", "read_image", """{"path":"guide.txt"}"""),
                ("bad2", "read_image", """{"path":".env.png"}"""),
                ("bad3", "read_image", """{"path":"missing.png"}""")),
            Answer("Reported invalid image paths."));
        await using (var rejectDesk = Open(options, rejectionService, token))
        {
            var rejectId = await rejectDesk.StartAsync(new("check bad images", "local", choice, false, null, null, false));
            await FinishedAsync(rejectDesk, rejectId, token);
            var badExchanges = rejectDesk.Read(rejectId, 1).Single().Result.Steps[0].Exchanges;
            Expect(badExchanges[0].Result is { Status: ToolStatus.Failed } &&
                badExchanges[0].Result.Content.Contains("Unsupported image format", StringComparison.Ordinal) &&
                badExchanges[1].Result is { Status: ToolStatus.Failed } &&
                badExchanges[1].Result.Content.Contains("Credential files and private metadata directories", StringComparison.Ordinal) &&
                badExchanges[2].Result is { Status: ToolStatus.Failed } &&
                badExchanges[2].Result.Content.Contains("File does not exist.", StringComparison.Ordinal),
                "Invalid format, protected path or missing file rejections did not reach Execution.");
        }

        // 4. Separate 5-image batch verifies the 4-image batch cap and final-request WebP synthesis.
        registry.SetLimits(choice, 16000, 1024, new(), 2, null);
        var boundedChoice = registry.Choices().Single();
        var boundedService = new ResponseFixture(
            ToolBatch(
                ("w1", "read_image", """{"path":"chart.webp"}"""),
                ("w2", "read_image", """{"path":"before.png"}"""),
                ("w3", "read_image", """{"path":"after.jpg"}"""),
                ("w4", "read_image", """{"path":"before.png"}"""),
                ("w5", "read_image", """{"path":"after.jpg"}""")),
            Answer("Synthesized with WebP."));
        await using var boundedDesk = Open(options, boundedService, token);
        var boundedId = await boundedDesk.StartAsync(new("inspect batch", "local", boundedChoice, false, null, null, false));
        await FinishedAsync(boundedDesk, boundedId, token);
        var boundedTurn = boundedDesk.Read(boundedId, 1).Single();
        var exchanges = boundedTurn.Result.Steps[0].Exchanges;
        Expect(boundedTurn.Result.Status == TurnStatus.Completed &&
            exchanges[0].Result is { Status: ToolStatus.Completed, OutputId: null } &&
            exchanges[3].Result.Status == ToolStatus.Completed &&
            exchanges[4].Result.Status == ToolStatus.Failed &&
            exchanges[4].Result.Content.Contains("At most 4 images", StringComparison.Ordinal),
            "5-image batch cap did not allow first 4 and reject 5th.");
        var finalWire = boundedService.Requests[1].GetRawText();
        Expect(finalWire.Contains("data:image/webp;base64," + WebpLosslessBase64, StringComparison.Ordinal),
            "Final answer-only synthesis request did not include the freshly read WebP image.");

        // 5. Same ReadImageTool instance across turns, rejected Prepare batches, and 12 MiB cumulative batch byte limit.
        await CheckBatchIsolationAsync(token);
    }

    private static async Task CheckBatchIsolationAsync(CancellationToken token)
    {
        var payload = new byte[3_670_016]; // 3.5 MiB each: 3 fit (10.5 MiB), 4th exceeds 12 MiB
        var session = new FixedImageSession(payload);
        var tool = WorkspaceTools.Create(session, includeImage: true).Single(t => t.Definition.Name == "read_image");
        var args = JsonDocument.Parse("""{"path":"shot.png"}""").RootElement;

        // Rejected batch: Prepare 4 calls and discard without executing. Must leave zero side effects.
        var sameTurn = Guid.NewGuid();
        var rejectedContext = new ToolContext(sameTurn, []);
        for (var i = 0; i < 4; i++)
            _ = tool.Prepare(rejectedContext, args);

        // Retry batch with the exact same TurnId and empty history must still allow 3 images within 12 MiB and reject the 4th on byte budget.
        var retryContext = new ToolContext(sameTurn, []);
        var results = new ToolResult[4];
        for (var i = 0; i < 4; i++)
            results[i] = await tool.Prepare(retryContext, args)(new($"c{i}", "read_image", """{"path":"shot.png"}"""), token);
        Expect(results[0].Status == ToolStatus.Completed &&
            results[1].Status == ToolStatus.Completed &&
            results[2].Status == ToolStatus.Completed &&
            results[3].Status == ToolStatus.Failed &&
            results[3].Content.Contains("12 MiB", StringComparison.Ordinal),
            "Rejected Prepare batch leaked state or 12 MiB batch limit did not enforce cleanly.");

        // Cross-turn reuse: Turn 1 uses all 4 small-image slots; Turn 2 with a new TurnId and empty history must succeed.
        var smallSession = new FixedImageSession(Convert.FromBase64String(PngBase64));
        var smallTool = WorkspaceTools.Create(smallSession, includeImage: true).Single(t => t.Definition.Name == "read_image");
        var turn1 = new ToolContext(Guid.NewGuid(), []);
        for (var i = 0; i < 4; i++)
        {
            var ok = await smallTool.Prepare(turn1, args)(new($"t1-{i}", "read_image", """{"path":"shot.png"}"""), token);
            Expect(ok.Status == ToolStatus.Completed, $"Turn 1 image {i + 1} failed unexpectedly.");
        }
        var overflow = await smallTool.Prepare(turn1, args)(new("t1-5", "read_image", """{"path":"shot.png"}"""), token);
        Expect(overflow.Status == ToolStatus.Failed && overflow.Content.Contains("At most 4 images", StringComparison.Ordinal),
            "5th image in Turn 1 was not rejected.");

        var turn2 = new ToolContext(Guid.NewGuid(), []);
        var nextTurnResult = await smallTool.Prepare(turn2, args)(new("t2-1", "read_image", """{"path":"shot.png"}"""), token);
        Expect(nextTurnResult.Status == ToolStatus.Completed && nextTurnResult.Image is not null,
            "Turn 2 with empty history was falsely rejected by Turn 1's image batch count.");
    }

    private sealed class FixedImageSession(byte[] bytes) : IWorkspaceSession
    {
        private readonly string _sha = new('a', 64);
        public WorkspaceBinding Target { get; } = new("test", "main", null, null, "local:test");
        public ProjectWorkspace? LocalWorkspace => null;

        public ISkillDirectory ProjectSkills(IReadOnlyList<string> protectedPaths)
        {
            throw new NotSupportedException();
        }

        public Task<WorkspaceResult<FileMatches>> FindFilesAsync(FileQuery query, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<WorkspaceResult<TextMatches>> SearchTextAsync(TextQuery query, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<WorkspaceResult<ReadResult>> ReadFileAsync(string path, int startLine = 1, int? endLine = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<WorkspaceResult<BashResult>> BashAsync(string command, string workdir = ".", int timeoutSeconds = 30, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<WorkspaceResult<PatchApplyResult>> ApplyPatchAsync(string patch, bool dryRun, CancellationToken cancellationToken = default, string? expectedRevision = null)
        {
            throw new NotSupportedException();
        }

        public Task<WorkspaceResult<ImageReadResult>> ReadImageAsync(string path, CancellationToken cancellationToken = default)
        {
            var image = new ImageReadResult(new ImageMetadata(path, "image/png", 1, 1, bytes.Length, _sha), bytes);
            return Task.FromResult(WorkspaceResult<ImageReadResult>.FromExecution(Guid.NewGuid(), CallOutcome.Completed, "NotStarted", image, null));
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    internal static async Task ReadImageCompaction(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        files.PrepareFiles();
        var hdPng = BuildSolidPng(1920, 1080);
        File.WriteAllBytes(Path.Combine(files.First, "hd.png"), hdPng);

        var options = await ConfigureAsync(files.Settings, token, "--root", files.First);
        var registry = options.Providers;
        registry.ConfigureModel(registry.Choices().Single(), "test", "", null, settings: new(new(InputModalities: "text,image")));

        // 1. read_file -> read_image (512x512, 640 visual tokens) -> auto-compaction -> post-compaction request
        //    MUST still deliver the unconsumed image, while the compaction request itself contains zero raw image bytes.
        var midPng = BuildSolidPng(512, 512);
        var midPngBase64 = Convert.ToBase64String(midPng);
        File.WriteAllBytes(Path.Combine(files.First, "mid.png"), midPng);
        File.WriteAllText(Path.Combine(files.First, "medium.txt"), string.Concat(Enumerable.Repeat("alpha beta gamma delta\n", 90)));

        registry.SetLimits(registry.Choices().Single(), 4096, 1024, new(), 6, null);
        registry.SetHarness(registry.Harness(), user: new(CompactAtPercent: 58));
        var compactChoice = registry.Choices().Single();

        var compactService = new ResponseFixture(
            ToolStream("r1", "read_file", """{"path":"medium.txt","start_line":1,"end_line":90}"""),
            ToolStream("img1", "read_image", """{"path":"mid.png"}"""),
            Answer("Checkpoint summarizing medium.txt."),
            ToolStream("r2", "read_file", """{"path":"notes.txt"}"""),
            Answer("Observed mid.png after compaction."));
        await using (var desk = Open(options, compactService, token))
        {
            var id = await desk.StartAsync(new("read then inspect mid", "local", compactChoice, false, null, null, false));
            await FinishedAsync(desk, id, token);
            var turn = desk.Read(id, 1).Single();
            Expect(turn.Result.Status == TurnStatus.Completed && compactService.Requests.Count == 5 &&
                turn.Result.Steps.Length == 5 && turn.Result.Steps[2].Compaction is not null,
                $"Expected compaction between read_image and visual delivery: status={turn.Result.Status}, requests={compactService.Requests.Count}, steps={turn.Result.Steps.Length}, error={turn.Result.Error}");

            var compactionWire = compactService.Requests[2].GetRawText();
            var visualWire = compactService.Requests[3].GetRawText();
            var afterVisualWire = compactService.Requests[4].GetRawText();
            Expect(!compactionWire.Contains("input_image", StringComparison.Ordinal) &&
                !compactionWire.Contains(midPngBase64, StringComparison.Ordinal),
                "Compaction request leaked raw image bytes.");
            Expect(visualWire.Contains("data:image/png;base64," + midPngBase64, StringComparison.Ordinal),
                "Auto-compaction stripped an unconsumed read_image before the model ever saw it.");
            Expect(!afterVisualWire.Contains(midPngBase64, StringComparison.Ordinal) &&
                turn.Result.Steps.SelectMany(s => s.Exchanges).All(e => e.Result.Image is null),
                "Post-compaction image bytes were not released after visual delivery.");
        }

        // 2. Oversized visual budget (1920x1080 ~4208 visual tokens in 4096 window) must degrade explicitly
        //    with a clear omission notice on BOTH final synthesis (maxRequests=2) and ordinary continuation (maxRequests=6).
        foreach (var maxRequests in new[] { 2, 6 })
        {
            registry.SetLimits(registry.Choices().Single(), 4096, 1024, new(), maxRequests, null);
            var budgetChoice = registry.Choices().Single();
            var budgetService = new ResponseFixture(
                ToolStream("hd1", "read_image", """{"path":"hd.png"}"""),
                Answer("Image could not fit in the visual budget."));
            await using var budgetDesk = Open(options, budgetService, token);
            var id = await budgetDesk.StartAsync(new("inspect hd", "local", budgetChoice, false, null, null, false));
            await FinishedAsync(budgetDesk, id, token);
            var turn = budgetDesk.Read(id, 1).Single();
            var secondWire = budgetService.Requests[1].GetRawText();
            var omittedParts = turn.Result.Diagnostics!.Requests[1].Input!.Parts
                .Where(p => p.Note?.Contains("图片已省略", StringComparison.Ordinal) == true)
                .ToArray();
            Expect(turn.Result.Status == TurnStatus.Completed && budgetService.Requests.Count == 2 &&
                !secondWire.Contains("input_image", StringComparison.Ordinal) &&
                secondWire.Contains("No image pixels were provided", StringComparison.Ordinal) &&
                omittedParts.Length == 1,
                $"Over-budget 1920x1080 image did not degrade explicitly for maxRequests={maxRequests}: status={turn.Result.Status}, error={turn.Result.Error}");
        }
    }

    private static string ToolBatch(params (string Id, string Name, string Arguments)[] calls)
    {
        var events = new StringBuilder();
        var items = new object[calls.Length];
        for (var i = 0; i < calls.Length; i++)
        {
            var (id, name, arguments) = calls[i];
            items[i] = Function(id, name, arguments);
            events.Append(Start(i, id, name)).Append(Finish(i, items[i]));
        }

        return events.Append(Completed(items)).ToString();
    }

    private static byte[] BuildSolidPng(int width, int height)
    {
        using var stream = new MemoryStream();
        stream.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // 8-bit grayscale
        ihdr[9] = 0;
        WritePngChunk(stream, "IHDR"u8, ihdr);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[width + 1];
            for (var y = 0; y < height; y++)
                zlib.Write(row);
        }
        WritePngChunk(stream, "IDAT"u8, compressed.ToArray());
        WritePngChunk(stream, "IEND"u8, []);
        return stream.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);

        var crc = 0xFFFF_FFFFu;
        crc = UpdateCrc(crc, type);
        crc = UpdateCrc(crc, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc ^ 0xFFFF_FFFFu);
        stream.Write(len);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
        }
        return crc;
    }
}
