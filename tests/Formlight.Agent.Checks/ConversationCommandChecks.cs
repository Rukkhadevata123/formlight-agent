using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ConversationCommandChecks
{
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

    internal static async Task ExportSafety(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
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
            var message = AssistantMessage(text, "export-msg");
            var summary = ReasoningItem("export-reasoning", "ENCRYPTED-SECRET-DO-NOT-EXPORT", "PRIVATE-SUMMARY-DO-NOT-EXPORT");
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
