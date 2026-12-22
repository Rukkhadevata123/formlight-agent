using System.Net;
using System.Text;
using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Models;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class ProviderChecks
{
    internal static async Task SharedCatalog()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var path = Path.Combine(files.Home, "settings.json");
        var catalog = new ProviderCatalog(path);
        var stale = new ProviderCatalog(path);
        catalog.Save("first", "https://provider.invalid/api", "one", "first-secret", false, true);
        catalog.Save("second", "https://api.openai.com/v1", "two", "other-secret", false, true);
        var other = catalog.Choices().Single(p => p.Id == "second");
        Expect(other is { MaxInputTokens: 272_000, MaxOutputTokens: 128_000 }, "Wrong default budget.");
        foreach (var (input, output) in new[] { (0, 1), (1, 0), (1, 128_001), (272_001, 128_000), (int.MaxValue, 1) })
        {
            try
            {
                catalog.SetTokenLimits(other, input, output);
                throw new InvalidOperationException("Invalid provider budget was accepted.");
            }
            catch (InvalidDataException) { }
        }
        // A CLI listing may still be reading the previous version while a Web tab saves new limits.
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            catalog.SetTokenLimits(other, 180_000, 32_000);
        other = catalog.Choices().Single(p => p.Id == "second");
        catalog.Update(other, false);
        catalog.Save("second", other.Address, other.Model, "new-secret", true, true);
        try
        {
            stale.Save("stale", other.Address, other.Model, "stale-secret", false, true);
            throw new InvalidOperationException("Overwrote another host's settings.");
        }
        catch (InvalidDataException) { }
        Expect(!File.ReadAllText(path).Contains("-secret", StringComparison.Ordinal), "Raw API key in registry.");
        var call = Function("lookup", "read_file", """{"path":"guide.txt"}""");
        File.WriteAllText(Path.Combine(files.First, "guide.txt"), "guide");
        var reasoning = new
        {
            type = "reasoning",
            id = "rs_test",
            summary = Array.Empty<object>(),
            encrypted_content = "opaque-provider-only"
        };
        foreach (var second in new[] { true, false })
        {
            var stream = Start(1, "lookup") + Finish(1, call) + Completed(reasoning, call);
            var stub = new ResponseFixture(stream, Answer("Answer."))
            {
                Credential = second ? "new-secret" : "first-secret",
                Endpoint = new(second ? "https://api.openai.com/v1/responses" : "https://provider.invalid/api/responses")
            };
            using var http = new HttpClient(stub);
            using var output = new StringWriter();
            using var trace = new StringWriter();
            var cli = new AskCommand(http);
            string[] select = second ? [] : ["--provider", "first"];
            var exit = await cli.RunAsync(["ask", "--root", files.First, "--settings", path, .. select, "Read guide"],
                output, trace, CancellationToken.None);
            Expect(exit == 0 && stub.Requests.Count == 2, $"Model failed: {trace}");
            var body = stub.Requests[1];
            var input = body.GetProperty("input");
            Expect(body.GetProperty("max_output_tokens").GetInt32() == (second ? 32_000 : 128_000) &&
                !body.TryGetProperty("max_input_tokens", out _), "Wrong provider token settings on the wire.");
            Expect(body.GetProperty("model").GetString() == (second ? "two" : "one") &&
                input[1].GetProperty("encrypted_content").GetString() == "opaque-provider-only" &&
                input[3].GetProperty("call_id").GetString() == "lookup" &&
                input[3].GetProperty("output").GetString()!.Contains("guide", StringComparison.Ordinal),
                "Lost the selected provider, opaque continuation or tool result.");
            Expect(await cli.RunAsync(["providers", "--settings", path], output, trace, CancellationToken.None) == 0 &&
                !output.ToString().Contains("-secret", StringComparison.Ordinal), "CLI exposed credentials.");
        }
        var history = new Core.ConversationStore(Path.Combine(files.Home, "conversations"));
        var resume = history.Latest().Single(t => t.Model!.StartsWith("first ·", StringComparison.Ordinal));
        using (var http = new HttpClient(new ResponseFixture(Answer("Still first.")) { Credential = "first-secret" }))
        {
            var exit = await new AskCommand(http).RunAsync(["ask", "--root", files.First, "--settings", path,
                "--resume", resume.ConversationId.ToString(), "Continue"], TextWriter.Null, TextWriter.Null, CancellationToken.None);
            Expect(exit == 0 && history.Recent(resume.ConversationId).First().Model == resume.Model,
                "Resume silently switched to a different provider.");
        }
        foreach (var record in Directory.EnumerateFiles(Path.Combine(files.Home, "conversations"), "*.json", SearchOption.AllDirectories))
        {
            var json = File.ReadAllText(record);
            Expect(!json.Contains("opaque-provider-only", StringComparison.Ordinal) && !json.Contains("-secret", StringComparison.Ordinal),
                "Leaked private state to history.");
        }
        var first = catalog.Choices().Single(p => p.Id == "first");
        catalog.Update(first, true);
        Expect(new ProviderCatalog(path).Choices() is [{ Id: "second", IsDefault: true, MaxInputTokens: 180_000, MaxOutputTokens: 32_000 }], "Provider removal did not persist.");
    }

    internal static async Task ServeAsync(string port)
    {
        var root = Path.Combine(Environment.CurrentDirectory, "demo-project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "guide.txt"), "The entry point is Program.cs.");
        JobChecks.Project(root);
        GeometryChecks.CopyReport(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await AgentServer.RunAsync(["--root", root, "--settings", "settings.json", "--port", port],
            new BrowserTransport(), deadline.Token);
    }

    // Exercise real HTTP, Blazor, Responses serialization and Bash. No requests leave the fixture.
    private sealed class BrowserTransport : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Expect(request.RequestUri == new Uri("https://provider.invalid/api/responses") &&
                request.Headers.Authorization?.Parameter == "browser-fixture", "Wrong browser provider.");
            var body = JsonElement.Parse(await request.Content!.ReadAsStringAsync(token));
            var input = body.GetProperty("input");
            string stream;
            if (input.GetRawText().Contains("nurbs-grid.json", StringComparison.Ordinal))
            {
                stream = GeometryChecks.Reply(input);
            }
            else if (input.GetRawText().Contains("background-build", StringComparison.Ordinal))
            {
                stream = input.EnumerateArray().Any(i => i.TryGetProperty("call_id", out _))
                    ? Answer("已提交后台构建，可在任务卡片查看进度。")
                    : JobChecks.StartJob();
            }
            else if (input.GetRawText().Contains("partial-report", StringComparison.Ordinal))
            {
                const string text = "## 项目结构\n\n- **命令行** \u0060src/cli\u0060\n\n| 模块 | 用途 |\n| --- | --- |\n| site | 发布 |\n\n" +
                    "<script>window.injected=true</script>\n\n\u0060\u0060\u0060sh\nctest --preset release-win";
                var limit = body.GetProperty("max_output_tokens").GetInt32();
                stream = Event(new { type = "response.output_text.delta", delta = text }) + Event(new
                {
                    type = "response.incomplete",
                    response = new
                    {
                        status = "incomplete",
                        incomplete_details = new { reason = "max_output_tokens" },
                        usage = new { input_tokens = 100, output_tokens = limit, total_tokens = limit + 100 }
                    }
                });
            }
            else if (input.EnumerateArray().Any(i => i.TryGetProperty("call_id", out _)))
            {
                stream = Answer("已核对 `guide.txt`。程序入口在 `Program.cs`，工作区检查已完成。");
            }
            else
            {
                var shell = Function("build", "bash", """{"command":"printf x >> count; while [ ! -e release ]; do sleep 0.15; done; printf verified"}""");
                var read = Function("guide", "read_file", """{"path":"guide.txt"}""");
                stream = Start(0, "build", "bash") + Finish(0, shell) + Start(1, "guide") + Finish(1, read) + Completed(shell, read);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(stream, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
