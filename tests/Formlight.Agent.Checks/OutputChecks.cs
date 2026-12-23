using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class OutputChecks
{
    internal static async Task PartialPreview()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        var changes = string.Concat(Enumerable.Range(1, 44).Select(n => $"*** Add File: 条目 {n}.txt\n+note {n}\n"));
        var patch = $"*** Begin Patch\n{changes}*** End Patch";
        var preview = Guid.Empty;
        var index = 0;
        var service = new ResponseFixture
        {
            Respond = request =>
            {
                var input = request.GetProperty("input");
                switch (++index)
                {
                    case 1:
                        return ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch }));
                    case 2:
                        var receipt = JsonElement.Parse(LastOutput(input));
                        preview = receipt.GetProperty("outputId").GetGuid();
                        Expect(receipt.GetProperty("data").GetProperty("changeCount").GetInt32() == 44 &&
                            receipt.GetProperty("omitted").GetArrayLength() == 2, "Unbounded change index.");
                        var page = Function("file", "read_output", JsonSerializer.Serialize(new
                        {
                            output_id = preview,
                            field = "diff",
                            file = "条目 22.txt"
                        }));
                        var list = Function("list", "read_output", JsonSerializer.Serialize(new { output_id = preview, field = "changes" }));
                        var commit = Function("commit", "commit_patch", JsonSerializer.Serialize(new { preview_id = preview }));
                        return Start(0, "file", "read_output") + Finish(0, page) + Start(1, "list", "read_output") + Finish(1, list)
                            + Start(2, "commit", "commit_patch") + Finish(2, commit) + Completed(page, list, commit);
                    case 3:
                        var data = input.EnumerateArray().Where(i => i.TryGetProperty("output", out _)).TakeLast(3)
                            .Select(i => JsonElement.Parse(i.GetProperty("output").GetString()!).GetProperty("data")).ToArray();
                        var file = data[0].GetProperty("content").GetString()!;
                        Expect(file.Contains("note 22", StringComparison.Ordinal) && !file.Contains("note 23", StringComparison.Ordinal)
                            && data[1].GetProperty("content").GetString()!.StartsWith("[{", StringComparison.Ordinal)
                            && data[2].GetProperty("diffMatchesPreview").GetBoolean(), "File, file index or receipt missing.");
                        return Answer("Partial.");
                    default:
                        throw new InvalidOperationException();
                }
            }
        };
        using var http = new HttpClient(service);
        var client = new ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "fixture");
        var result = await new AgentLoop(client, WorkspaceTools.Create(session, true), 4).RunAsync("Inspect.");
        Expect(result is { Status: TurnStatus.Completed, Evidence.Commits: 1 } &&
            result.VisibleDiff(preview, 2).Length == 2 && result.VisibleDiff(preview, 3).Length == 3,
            $"A matching revision or same-batch page counted as prior full review on request {index}: {result.Error}");
    }

    internal static async Task PageLimits()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        const string path = "输出 data.txt";
        var original = "a😈\r\n" + string.Concat(Enumerable.Repeat("计数😈", 5000));
        File.WriteAllText(Path.Combine(files.First, path), original);
        var batch = Enumerable.Range(0, 6).Select(n => Function($"f{n}", "read_file", JsonSerializer.Serialize(new { path }))).ToArray();
        var verify = Function("verify", "bash", """{"command":"cat '输出 data.txt'","verify":true}""");
        var stream = string.Concat(batch.Select((item, i) => Start(i, $"f{i}") + Finish(i, item)))
            + Start(batch.Length, "verify", "bash") + Finish(batch.Length, verify) + Completed([.. batch, verify]);
        var index = 0;
        var id = Guid.Empty;
        var cursor = 0;
        string ReadPage(int offset)
        {
            return JsonSerializer.Serialize(new { output_id = id, field = "content", offset, length = 8192 });
        }
        var service = new ResponseFixture
        {
            Respond = request =>
            {
                var input = request.GetProperty("input");
                switch (++index)
                {
                    case 1:
                        return stream;
                    case 2:
                        var outputs = input.EnumerateArray().Where(i => i.TryGetProperty("output", out _))
                            .Select(i => JsonElement.Parse(i.GetProperty("output").GetString()!)).ToArray();
                        id = outputs[0].GetProperty("outputId").GetGuid();
                        Expect(outputs.Length == 7 && outputs.All(o => o.GetProperty("contextTruncated").GetBoolean()) &&
                            outputs[0].GetProperty("data").GetProperty("truncated").GetBoolean() &&
                            outputs[^1].GetProperty("omitted")[0].GetProperty("start").GetInt32() >
                            outputs[0].GetProperty("omitted")[0].GetProperty("start").GetInt32(),
                            "The verification output did not receive its larger share.");
                        File.WriteAllText(Path.Combine(files.First, path), "replacement");
                        return ToolStream("page", "read_output", ReadPage(0));
                    case 3:
                        var page = JsonElement.Parse(LastOutput(input)).GetProperty("data");
                        cursor = page.GetProperty("nextOffset").GetInt32();
                        Expect(cursor is > 4 and < 8192 && page.GetProperty("end").GetInt32() == cursor &&
                            page.GetProperty("content").GetString() == original[..cursor], "Page ignored the budget or reopened the file.");
                        return ToolStream("next", "read_output", ReadPage(cursor));
                    case 4:
                        var next = JsonElement.Parse(LastOutput(input)).GetProperty("data");
                        var end = next.GetProperty("end").GetInt32();
                        Expect(next.GetProperty("start").GetInt32() == cursor && end > cursor &&
                            next.GetProperty("content").GetString() == original[cursor..end], "Cursor skipped or duplicated data.");
                        return ToolStream("invalid", "read_output", ReadPage(2));
                    default:
                        return Answer("Checked.");
                }
            }
        };
        using var http = new HttpClient(service);
        var client = new ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "fixture", maxInputTokens: 24_000);
        var turn = await new AgentLoop(client, WorkspaceTools.Create(session), 6).RunAsync("Page.");
        Expect(turn.Status == TurnStatus.Completed && index == 5 && turn.Steps[3].Exchanges[0].Result.Status == ToolStatus.Failed &&
            turn.Diagnostics!.Requests[1].Input is { ToolOutputs: < 10_000 } evidence &&
            evidence.Parts.Any(p => p.Note?.Contains("执行端已截断", StringComparison.Ordinal) == true),
            $"Unexpected page result on request {index}: {turn.Error}");
        var limited = await session.BashAsync("printf '%0140000d' 1");
        Expect(limited is { CaptureIncomplete: true, Data: { OutputTruncated: true, Stdout.Length: 131072 } },
            "A capped local capture looked complete.");
    }

    internal static async Task RecoverLog()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        await using var host = new LocalWorkspaceHost(await files.CatalogAsync(default));
        await using var session = await host.OpenAsync("alpha", "main");
        const string command = """printf '%020000d\n' 1; echo "sample.cs:7: error CS0103 $(cat secret.txt) 😈"; printf '%020000d' 2; echo warning >&2; exit 1""";
        var invocation = JsonSerializer.Serialize(new { command, verify = true });
        File.WriteAllText(Path.Combine(files.First, "secret.txt"), "dummy-fixture");
        var index = 0;
        var page = "";
        var service = new ResponseFixture
        {
            Respond = request =>
            {
                var input = request.GetProperty("input");
                switch (++index)
                {
                    case 1:
                        return ToolStream("build", "bash", invocation);
                    case 2:
                        var result = JsonElement.Parse(LastOutput(input));
                        Expect(result.TryGetProperty("outputId", out var source) && result.GetProperty("contextTruncated").GetBoolean(),
                            "A hidden diagnostic has no recoverable output ID.");
                        var data = result.GetProperty("data");
                        Expect(data.GetProperty("outputTruncated").GetBoolean() && !data.GetProperty("captureIncomplete").GetBoolean()
                            && data.GetProperty("stderr").GetString()!.Contains("warning", StringComparison.Ordinal) &&
                            !data.GetProperty("stdout").GetString()!.Contains("CS0103", StringComparison.Ordinal) &&
                            result.GetProperty("omitted")[0].GetProperty("diagnosticLines")[0].GetInt32() == 2,
                            "Missing execution boundary, diagnostic location or stderr.");
                        page = JsonSerializer.Serialize(new { output_id = source, field = "stdout", start_line = 2, end_line = 2 });
                        return ToolStream("recover", "read_output", page);
                    case 3:
                        Expect(LastOutput(input).Contains("CS0103", StringComparison.Ordinal) &&
                            LastOutput(input).Contains("[redacted]", StringComparison.Ordinal), "Missing sanitized middle diagnostic.");
                        return Answer("sample.cs:7");
                    default:
                        throw new InvalidOperationException();
                }
            }
        };
        using var http = new HttpClient(service);
        var client = new ResponsesModelClient(http, new("https://provider.invalid/api"), "dummy-fixture", "fixture");
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        using var turn = store.Begin(session.Target, "Find the error.", editing: true);
        var tools = WorkspaceTools.Create(session, true, new OutputRedactor("dummy-fixture").Json);
        var result = await new AgentLoop(client, tools, 4).RunAsync(turn);
        var saved = store.Latest().Single().Result;
        Expect(result.Status == TurnStatus.Completed && saved.Evidence?.Failed == 1 &&
            saved.Steps[0].Exchanges[0].Result.Content.Contains("CS0103", StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(saved).Contains("dummy-fixture", StringComparison.Ordinal), $"Lost log: {result.Error}");
        await using var other = await host.OpenAsync("beta", "main");
        foreach (var selected in new[] { tools, WorkspaceTools.Create(other) })
        {
            var model = new RecordingModel([.. Call("stale", page, "read_output"), new ResponseCompleted()], [new ResponseCompleted()]);
            var stale = await new AgentLoop(model, selected).RunAsync("Try another turn.");
            Expect(stale.Steps[0].Exchanges[0].Result.Status == ToolStatus.Failed, "Output escaped its original turn.");
        }
    }
}
