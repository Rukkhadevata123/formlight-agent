using System.Text.Json;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

// Exercise real HTTP, Blazor, Responses serialization and Bash. No requests leave the fixture.
internal static class BrowserFixture
{
    internal static async Task ServeAsync(string port)
    {
        var root = Path.Combine(Environment.CurrentDirectory, "demo-project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "guide.txt"), "The entry point is Program.cs.");
        JobChecks.Project(root);
        GeometryChecks.CopyReport(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await AgentServer.RunAsync(["--root", root, "--settings", "settings.json", "--port", port],
            new ResponseFixture { Credential = "browser-fixture", Respond = Respond }, deadline.Token);
    }

    private static string Respond(JsonElement body)
    {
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
        return stream;
    }
}
