using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Components.Transcript;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class OutputChecks
{
    internal static async Task EmptySearchFilters(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        File.WriteAllText(Path.Combine(files.First, "source.cs"), "unique-search-marker");
        var tools = WorkspaceTools.Create(session);
        var context = new ToolContext(Guid.NewGuid(), []);
        async Task<ToolResult> Run(string name, string args)
        {
            var tool = tools.Single(t => t.Definition.Name == name);
            return await tool.Prepare(context, JsonElement.Parse(args))(new("test", name, args), token);
        }
        foreach (var (name, empty, omitted) in new[]
        {
            ("find_files", """{"name":"","glob":""}""", "{}"),
            ("search_text", """{"query":"unique-search-marker","glob":""}""", """{"query":"unique-search-marker"}""")
        })
        {
            var actual = await Run(name, empty);
            var expected = await Run(name, omitted);
            Expect(actual.Status == ToolStatus.Completed && expected.Status == ToolStatus.Completed &&
                JsonElement.Parse(actual.Content).GetProperty("data").GetRawText() ==
                JsonElement.Parse(expected.Content).GetProperty("data").GetRawText(),
                "Empty optional filters must behave like omitted filters.");
        }
        foreach (var (name, args) in new[]
        {
            ("find_files", """{"name":17}"""),
            ("find_files", """{"name":"","name":null}"""),
            ("find_files", """{"glob":"../*"}"""),
            ("search_text", """{"query":"","glob":""}"""),
            ("search_text", """{"query":"marker","name":""}"""),
            ("search_text", """{"query":"marker","directory":""}""")
        })
        {
            try
            {
                await Run(name, args);
                throw new InvalidOperationException($"Invalid search accepted: {name} {args}");
            }
            catch (ToolArgumentException) { }
        }
    }

    internal static async Task SearchPages(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var path = Path.Combine(files.First, "source.cs");
        File.WriteAllLines(path, Enumerable.Range(1, 80).Select(n => $"lookup {n}"));
        var service = new ResponseFixture
        {
            Respond = request =>
            {
                var outputs = request.GetProperty("input").EnumerateArray().Where(item => item.TryGetProperty("output", out _))
                    .Select(item => JsonElement.Parse(item.GetProperty("output").GetString()!)).ToArray();
                if (outputs.Length == 0)
                    return ToolStream("find", "find_files", """{"name":"source"}""");
                if (outputs.Length == 1)
                {
                    Expect(outputs[0].GetProperty("data").GetProperty("content").ValueEquals("source.cs"), "Wrong file list.");
                    return ToolStream("search", "search_text", """{"query":"lookup","glob":"*.cs","limit":60}""");
                }
                if (outputs.Length == 2)
                {
                    var data = outputs[1].GetProperty("data");
                    Expect(data.GetProperty("count").GetInt32() == 60 && data.GetProperty("truncated").GetBoolean() &&
                        !data.GetProperty("scanLimited").GetBoolean() && outputs[1].GetProperty("contextTruncated").GetBoolean(),
                        "Lost the distinction between search limits and the model's input budget.");
                    File.WriteAllText(path, "replacement");
                    return ToolStream("page", "read_output", JsonSerializer.Serialize(new
                    {
                        output_id = outputs[1].GetProperty("outputId").GetGuid(),
                        field = "content",
                        start_line = 30,
                        end_line = 30
                    }));
                }
                Expect(outputs[2].GetProperty("data").GetProperty("content").GetString()?.Trim() == "source.cs:30: lookup 30",
                    "Paging reran a search or lost the one-based source location.");
                return Answer("Checked.");
            }
        };
        using var http = new HttpClient(service);
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(session.Target, "Find a match.", policy: new(ToolItemTokens: 80));
        var result = await new AgentLoop(Client(http), WorkspaceTools.Create(session), 6).RunAsync(turn, token);
        Expect(result.Status == TurnStatus.Completed && service.Requests.Count == 4, $"Search paging failed: {result.Error}");
        var search = new TurnDetails(turn.Snapshot).Calls.Single(c => c.Name == "search_text");
        Expect(ToolGroup.Collect([search, search]).Single().Title.Contains("部分结果", StringComparison.Ordinal),
            "Folding searches hid incomplete results.");
    }

    internal static async Task ReadCoverage(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var file = Path.Combine(files.First, "ranges.txt");
        var shared = new string('x', 5100) + "🌿\r\n";
        File.WriteAllText(file, "first\n" + shared + "last\n");
        const string next = """{"path":"ranges.txt","start_line":2}""";
        var read = Function("large", "read_file", """{"path":"ranges.txt","end_line":2}""");
        var small = Function("small", "read_file", """{"path":"guide.txt"}""");
        var service = new ResponseFixture(Start(0, "large") + Finish(0, read) + Start(1, "small") + Finish(1, small)
            + Completed(read, small), ToolStream("overlap", "read_file", next), ToolStream("changed", "read_file", next),
            Answer("Checked."))
        {
            BeforeResponse = (number, _) =>
            {
                if (number == 2)
                    File.WriteAllText(file, "first\nmodified\nlast\n");
                return Task.CompletedTask;
            }
        };
        using var http = new HttpClient(service);
        var store = new ConversationStore(files.History);
        using var turn = store.Begin(session.Target, "Compare ranges.", policy: new(ToolBatchTokens: 850, ToolItemTokens: 800));
        var result = await new AgentLoop(Client(http), WorkspaceTools.Create(session), 6).RunAsync(turn, token);
        var first = JsonElement.Parse(service.Requests[1].GetProperty("input").EnumerateArray()
            .First(item => item.TryGetProperty("output", out _)).GetProperty("output").GetString()!);
        var overlap = JsonElement.Parse(LastOutput(service.Requests[2].GetProperty("input"))).GetProperty("data");
        var changed = JsonElement.Parse(LastOutput(service.Requests[3].GetProperty("input"))).GetProperty("data");
        var text = first.GetProperty("data").GetProperty("content").GetString()!;
        Console.WriteLine($"Initial read {text.Length}/{shared.Length + 6}, overlap body {overlap.GetProperty("content").GetString()!.Length}.");
        Expect(text == "first\n" + shared, "The short result stranded the other read's budget.");
        Expect(overlap.GetProperty("content").GetString() == "last\n" &&
            overlap.GetProperty("reused").GetProperty("callId").GetGuid() == first.GetProperty("callId").GetGuid() &&
            overlap.GetProperty("reused").GetProperty("startLine").GetInt32() == 2 &&
            overlap.GetProperty("contentStartLine").GetInt32() == 3 &&
            !changed.TryGetProperty("reused", out _) && changed.GetProperty("content").GetString() == "modified\nlast\n" &&
            result.Steps[1].Exchanges.Single().Result.Content.Contains(new string('x', 5100), StringComparison.Ordinal),
            "Overlap lost the source, hid a change or mutated the original receipt.");
    }

    internal static async Task PartialPreview(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
        var payload = string.Concat(Enumerable.Repeat("a1b2", 50));
        var changes = string.Concat(Enumerable.Range(1, 44).Select(n => $"*** Add File: 条目 {n}.txt\n+note {n} {payload}\n"));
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
        var client = Client(http);
        var result = await new AgentLoop(client, WorkspaceTools.Create(session, true), 4).RunAsync("Inspect.", token);
        Expect(result is { Status: TurnStatus.Completed, Evidence.Commits: 1 } &&
            result.VisibleDiff(preview, 2).Length == 2 && result.VisibleDiff(preview, 3).Length == 3,
            $"A matching revision or same-batch page counted as prior full review on request {index}: {result.Error}");
    }

    internal static async Task PageLimits(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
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
        string ReadPage(int offset, int length = 8192)
        {
            return JsonSerializer.Serialize(new { output_id = id, field = "content", offset, length });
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
                        return ToolStream("duplicate", "read_output", ReadPage(0, cursor));
                    case 5:
                        var reused = JsonElement.Parse(LastOutput(input)).GetProperty("data");
                        Expect(!reused.TryGetProperty("content", out _) && reused.GetProperty("end").GetInt32() == cursor &&
                            reused.GetProperty("reused").GetProperty("callId").GetGuid() == id,
                            "An already visible page lost its range or repeated its body.");
                        return ToolStream("invalid", "read_output", ReadPage(2));
                    default:
                        return Answer("Checked.");
                }
            }
        };
        using var http = new HttpClient(service);
        var client = Client(http, maxInputTokens: 24_000);
        var turn = await new AgentLoop(client, WorkspaceTools.Create(session), 7).RunAsync("Page.", token);
        Expect(turn.Status == TurnStatus.Completed && index == 6 && turn.Steps[4].Exchanges[0].Result.Status == ToolStatus.Failed &&
            turn.Diagnostics!.Requests[1].Input is { ToolOutputs: < 10_000 } evidence &&
            evidence.Parts.Any(p => p.Note?.Contains("执行端已截断", StringComparison.Ordinal) == true),
            $"Unexpected page result on request {index}: {turn.Error}");
        Expect(!Guidance(service.Requests[3]).Contains("Change strategy", StringComparison.Ordinal) &&
            Guidance(service.Requests[4]).Contains("Change strategy", StringComparison.Ordinal),
            "Repetition must reflect visible ranges, not different page arguments.");
        var limited = await session.BashAsync("printf '%0140000d' 1", cancellationToken: token);
        Expect(limited is { CaptureIncomplete: true, Data: { OutputTruncated: true, Stdout.Length: 131072 } },
            "A capped local capture looked complete.");
    }

    internal static async Task RecoverLog(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await using var host = await files.OpenHostAsync(token);
        await using var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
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
                            result.GetProperty("omitted")[0].GetProperty("diagnostics")[0].GetProperty("text")
                                .GetString()!.Contains("CS0103 [redacted]", StringComparison.Ordinal) &&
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
        var client = Client(http);
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        using var turn = store.Begin(session.Target, "Find the error.", editing: true);
        var tools = WorkspaceTools.Create(session, true, new OutputRedactor("dummy-fixture").Json);
        var result = await new AgentLoop(client, tools, 4).RunAsync(turn, token);
        var saved = store.Latest().Single().Result;
        Expect(result.Status == TurnStatus.Completed && saved.Evidence?.Failed == 1 &&
            saved.Steps[0].Exchanges[0].Result.Content.Contains("CS0103", StringComparison.Ordinal) &&
            !JsonSerializer.Serialize(saved).Contains("dummy-fixture", StringComparison.Ordinal), $"Lost log: {result.Error}");
        await using var other = await host.OpenAsync("beta", "main", cancellationToken: token);
        foreach (var selected in new[] { tools, WorkspaceTools.Create(other) })
        {
            var model = new RecordingModel([.. Call("stale", page, "read_output"), new ResponseCompleted()], [new ResponseCompleted()]);
            var stale = await new AgentLoop(model, selected).RunAsync("Try another turn.", token);
            Expect(stale.Steps[0].Exchanges[0].Result.Status == ToolStatus.Failed, "Output escaped its original turn.");
        }
    }
}
