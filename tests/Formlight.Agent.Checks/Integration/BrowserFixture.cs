using System.Text.Json;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks.Integration;

// Exercise real HTTP, Blazor, Responses serialization and Bash. No requests leave the fixture.
internal static class BrowserFixture
{
    internal static async Task ServeAsync(string port)
    {
        var root = Path.Combine(Environment.CurrentDirectory, "demo-project");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "guide.txt"), "The entry point is Program.cs.");
        var chineseDir = Directory.CreateDirectory(Path.Combine(root, "示例 源码"));
        File.WriteAllText(Path.Combine(chineseDir.FullName, "检索目标.cs"), "// 🚀 跨页工具结果 · 🌿\npublic static class TargetModule { }\n");
        JobChecks.Project(root);
        GeometryChecks.CopyReport(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await new GitChecks(deadline.Token).SeedAsync(Path.Combine(Environment.CurrentDirectory, "review-example"));
        var second = Directory.CreateDirectory(Path.Combine("other", "demo-project"));
        File.WriteAllText(Path.Combine(second.FullName, "guide.txt"), "A different entry point.");
        // No HTTP shutdown route. Only the driver writes to the fixture's private root.
        using var stop = new FileSystemWatcher(Environment.CurrentDirectory, "stop-host");
        stop.Created += (_, _) => deadline.Cancel();
        stop.EnableRaisingEvents = true;
        var refused = 0;
        await AgentServer.RunAsync(["--settings", "settings.json", "--port", port],
            new ResponseFixture
            {
                Credential = "browser-fixture",
                Web = WebChecks.PublicDocument,
                Refuse = _ => File.Exists("rate-limit-once") && Interlocked.Exchange(ref refused, 1) == 0
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") } : null,
                DirectoryPage = _ => """{"data":[{"id":"demo-model"},{"id":"alternate","input_modalities":["text","image"],"context_window":1048576,"max_output_tokens":128000}]}""",
                BeforeResponse = (_, token) => File.Exists("hold-review") ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask,
                Respond = Respond
            }, deadline.Token);
    }

    private static string Respond(JsonElement body)
    {
        var input = body.GetProperty("input");
        string stream;
        if (body.GetProperty("instructions").GetString()!.Contains("Minimal connectivity check", StringComparison.Ordinal))
        {
            var outputs = input.EnumerateArray().Where(i => i.TryGetProperty("output", out _)).ToArray();
            if (outputs.Length == 0)
            {
                Expect(body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).SequenceEqual(["echo_probe"]),
                    "Browser probe exposed unexpected tools.");
                return ToolStream("browser-probe-1", "echo_probe", """{"token":"probe-ok"}""");
            }
            Expect(!body.TryGetProperty("tools", out var tools) || tools.GetArrayLength() == 0,
                "Browser probe continuation exposed tools.");
            Expect(outputs[0].GetProperty("call_id").ValueEquals("browser-probe-1") &&
                outputs[0].GetProperty("output").GetString()!.Contains("probe-ok", StringComparison.Ordinal),
                "Browser probe continuation lost call_id or echo output.");
            return Answer("probe-ok");
        }
        var latestPrompt = input.EnumerateArray()
            .Where(item => item.TryGetProperty("role", out var role) && role.ValueEquals("user") &&
                item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            .SelectMany(item => item.GetProperty("content").EnumerateArray())
            .Where(part => part.TryGetProperty("text", out _))
            .Select(part => part.GetProperty("text").GetString() ?? "")
            .LastOrDefault() ?? "";
        if (latestPrompt.Contains("personalization-browser", StringComparison.Ordinal))
        {
            var sent = input.GetRawText();
            Expect(latestPrompt == "personalization-browser Explain personalization-src/my file.cs" &&
                sent.Contains("BROWSER-SCOPED-RULE", StringComparison.Ordinal) &&
                sent.Contains("BROWSER-MANUAL-SKILL", StringComparison.Ordinal), "Expanded command or scoped guidance was missing.");
            return Answer("已核对个性化规则");
        }
        if (latestPrompt.Contains("workbench-browser", StringComparison.Ordinal))
        {
            var calls = input.EnumerateArray().Count(i => i.TryGetProperty("type", out var kind) && kind.ValueEquals("function_call_output"));
            const string patch = "*** Begin Patch\n*** Update File: workbench/target.txt\n@@\n-before\n+after\n*** End Patch";
            return calls switch
            {
                0 => ToolStream("diagnostic", "bash", """{"command":"printf 'workbench/target.txt:1:2: error: fixture diagnostic\\n' >&2; exit 1","verify":true}"""),
                1 => ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch })),
                2 => CommitPreview(input),
                _ => Answer("已提交修改。")
            };
        }
        if (latestPrompt.Contains("question-browser-draft", StringComparison.Ordinal))
            return ToolStream("browser-question", "ask_user", InteractionChecks.Blocking);
        if (latestPrompt.Contains("question-browser-resume", StringComparison.Ordinal))
        {
            Expect(Guidance(body).Contains("beta", StringComparison.Ordinal), "User answer was not delivered.");
            return Answer("答复已接收。");
        }
        if (latestPrompt.Contains("plan-browser-edit", StringComparison.Ordinal))
        {
            var observed = input.EnumerateArray().Any(i => i.TryGetProperty("call_id", out var id) && id.ValueEquals("browser-plan-progress") && i.TryGetProperty("output", out _));
            return observed ? Answer("任务进度已记录，未运行验证。") : ToolStream("browser-plan-progress", "update_plan", PlanChecks.Done);
        }
        if (latestPrompt.Contains("plan-browser-draft", StringComparison.Ordinal))
        {
            var observed = input.EnumerateArray().Any(i => i.TryGetProperty("call_id", out var id) && id.ValueEquals("browser-plan-draft") && i.TryGetProperty("output", out _));
            if (observed)
                return Answer("只读计划等待确认。");
            var tools = body.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToArray();
            Expect(tools.Contains("update_plan") && !tools.Any(t => t is "bash" or "apply_patch" or "commit_patch" or "start_job"), "Planning exposed execution grants.");
            return ToolStream("browser-plan-draft", "update_plan", PlanChecks.Draft);
        }
        if (latestPrompt.Contains("organize-tool-quote", StringComparison.Ordinal))
        {
            var texts = input.EnumerateArray()
                .Where(item => item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                .SelectMany(item => item.GetProperty("content").EnumerateArray())
                .Where(part => part.TryGetProperty("text", out _))
                .Select(part => part.GetProperty("text").GetString() ?? "")
                .ToArray();
            Expect(texts.Any(t => t.Contains("🚀 跨页工具结果", StringComparison.Ordinal)),
                "Same-conversation emoji tool quote did not reach the model.");
            return Answer("已核对同对话工具回执引用。");
        }
        if (latestPrompt.Contains("organize-step", StringComparison.Ordinal))
        {
            return Answer("已记录后续进展。");
        }
        if (latestPrompt.Contains("organize-seed", StringComparison.Ordinal))
        {
            return input.EnumerateArray().Any(i => i.TryGetProperty("output", out _))
                ? DiagnosticAnswer("已核对 `示例 源码/检索目标.cs` 中的 🚀 跨页工具结果。", "low")
                : ToolStream("cn-read", "read_file", """{"path":"示例 源码/检索目标.cs"}""");
        }
        if (latestPrompt.Contains("organize-twin", StringComparison.Ordinal))
        {
            return input.EnumerateArray().Any(i => i.TryGetProperty("output", out _))
                ? Answer("同名对话的另一条结果已保存。")
                : ToolStream("twin-emoji", "bash", """{"command":"printf '🎯 第二个同名对话\\n'"}""");
        }
        if (input.GetRawText().Contains("web-lookup-check", StringComparison.Ordinal))
        {
            var outputs = input.EnumerateArray().Count(i => i.TryGetProperty("output", out _));
            return outputs switch
            {
                0 => ToolStream("links", "web_search", WebChecks.Search),
                1 => ToolStream("open", "web_fetch", JsonSerializer.Serialize(new { url = WebChecks.Link })),
                _ => Answer($"已核对[参考文档]({WebChecks.Link})。")
            };
        }
        if (body.GetProperty("instructions").GetString()!.Contains("Git comparison", StringComparison.Ordinal))
        {
            GitChecks.ExpectReviewTools(body);
            Expect(input.GetRawText().Contains("a[a.Length]", StringComparison.Ordinal), "Missing read-only Git review.");
            return Answer("""
                {"findings":[{"severity":"P1","path":"Bounds.cs","line":1,"issue":"读取最后一个元素时越界","evidence":"数组下标从 0 开始。非空数组的最后一个有效下标是 `Length - 1`，改为 `Length` 后，调用会抛出 `IndexOutOfRangeException`。","verify":"用单元素数组 `[42]` 调用 `Last`，断言返回 42。"}],"limitations":"只检查了当前差异，未执行编译或单元测试。"}
                """);
        }
        if (input.GetRawText().Contains("Bounds.cs", StringComparison.Ordinal))
        {
            return input.EnumerateArray().Any(i => i.TryGetProperty("call_id", out _))
                ? Answer("已通过 Bash 更新 `Bounds.cs`。未运行测试。")
                : ToolStream("git-bash", "bash", """{"command":"echo 'static int Last(int[] a) => a[a.Length];' > Bounds.cs"}""");
        }
        if (body.GetProperty("instructions").GetString()!.Contains("conversation checkpoint", StringComparison.Ordinal))
        {
            return !body.TryGetProperty("tools", out _) && input.GetRawText().Contains("keep guide.txt", StringComparison.Ordinal)
                ? Answer("已核对 `guide.txt`，入口在 `Program.cs`。后续仍需运行验证。")
                : throw new InvalidOperationException("Missing compaction focus or unexpected tools.");
        }
        if (body.GetProperty("instructions").GetString()!.Contains("temporary question", StringComparison.Ordinal))
        {
            Expect(!body.TryGetProperty("tools", out _), "Temporary question exposed tools.");
            return Answer("这个命令会等待编译完成。临时追问可以同时进行。");
        }
        if (input.GetRawText().Contains("paging-check", StringComparison.Ordinal))
        {
            var outputs = input.EnumerateArray().Where(item => item.TryGetProperty("output", out _)).ToArray();
            if (outputs.Length == 0)
                return ToolStream("source", "read_file", """{"path":"pages.txt"}""");
            if (outputs.Length > 7)
                return Answer("已核对各段输出，其中一处超出范围。");
            var id = JsonElement.Parse(outputs[0].GetProperty("output").GetString()!).GetProperty("callId").GetGuid();
            var firstPage = outputs.Length - 1;
            var pages = Enumerable.Range(firstPage, firstPage == 0 ? 6 : 19).Select(i => Function($"page-{i}", "read_output",
                JsonSerializer.Serialize(new { output_id = id, field = "content", offset = i == 12 ? 50000 : 2000 + i * 100, length = 100 }))).ToArray();
            return string.Concat(pages.Select((page, i) => Start(i, $"page-{firstPage + i}", "read_output") + Finish(i, page))) + Completed(pages);
        }
        if (input.GetRawText().Contains("finish-check", StringComparison.Ordinal))
        {
            if (!body.TryGetProperty("tools", out _))
            {
                Expect(input.GetRawText().Contains("known-result", StringComparison.Ordinal) &&
                    input.GetRawText().Contains("Skipped", StringComparison.Ordinal), "Lost evidence at the finish boundary.");
                return Answer("已根据回执收尾。\n\n```cs\nreturn true;\n```");
            }
            var observed = input.EnumerateArray().Count(item => item.TryGetProperty("output", out _));
            if (observed < 3)
            {
                var range = new { path = "review.txt", start_line = observed + 1, end_line = observed + 1 };
                return ToolStream($"guide-{observed}", "read_file", JsonSerializer.Serialize(range));
            }
            var pending = Function("held", "bash", """{"command":"while [ ! -e finish-ready ]; do sleep 0.1; done; cat finish-ready"}""");
            var unused = Function("unused", "read_file", """{"path":"guide.txt"}""");
            return Start(0, "held", "bash") + Finish(0, pending) + Start(1, "unused") + Finish(1, unused) + Completed(pending, unused);
        }
        if (input.GetRawText().Contains("quote-check", StringComparison.Ordinal))
        {
            Expect(input.GetRawText().Contains("guide.txt:1", StringComparison.Ordinal) &&
                !input.GetRawText().Contains("attachment-check", StringComparison.Ordinal), "Quote leaked adjacent messages.");
            return Answer("已核对所选引用。");
        }
        if (input.GetRawText().Contains("branch-check", StringComparison.Ordinal))
        {
            Expect(!input.GetRawText().Contains("MEMORY-ONE", StringComparison.Ordinal) &&
                input.GetRawText().Contains("MEMORY-SHARED", StringComparison.Ordinal) &&
                !input.GetRawText().Contains("data:image/", StringComparison.Ordinal), "Wrong branch context.");
            return Answer("新分支只使用共享记忆。");
        }
        if (input.GetRawText().Contains("attachment-check", StringComparison.Ordinal))
        {
            if (input.EnumerateArray().Any(i => i.TryGetProperty("output", out _)))
                return Answer("入口在 `示例 源码/应用.cs:2-3`。另见 [启动位置](示例%20源码/应用.cs#L2) 和 guide.txt:1。");
            var text = input.GetRawText();
            Expect(text.Contains("MyApp.Run()", StringComparison.Ordinal) &&
                !text.Contains("using Demo", StringComparison.Ordinal) && !text.Contains("MyApp.Run();", StringComparison.Ordinal) &&
                text.Contains("data:image/png;base64,", StringComparison.Ordinal), "Missing image or wrong file selection.");
            return ToolStream("entry", "search_text", """{"query":"MyApp.Run","glob":"应用.cs"}""");
        }
        if (input.GetRawText().Contains("skill-check", StringComparison.Ordinal))
        {
            var wire = input.GetRawText();
            Expect(wire.Contains("inspect (project)", StringComparison.Ordinal) &&
                wire.Contains("global-rule", StringComparison.Ordinal), "Missing skill index or global guidance.");
            return wire.Contains("inspect-entry", StringComparison.Ordinal)
                ? Answer("已按项目技能核对入口。")
                : ToolStream("inspect", "read_skill", """{"name":"inspect"}""");
        }
        if (input.GetRawText().Contains("model-check", StringComparison.Ordinal))
        {
            var effort = body.TryGetProperty("reasoning", out var reasoning) ? reasoning.GetProperty("effort").GetString()! : "omitted";
            stream = input.EnumerateArray().Any(i => i.TryGetProperty("call_id", out _))
                ? DiagnosticAnswer($"Received {body.GetProperty("model")} / {effort}", effort)
                : ToolStream("inspect", "read_file", """{"path":"guide.txt"}""");
        }
        else if (input.GetRawText().Contains("ui-patch", StringComparison.Ordinal))
        {
            stream = EditGuide(input);
        }
        else if (input.GetRawText().Contains("nurbs-grid.json", StringComparison.Ordinal))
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
            const string text = """
                ## 项目结构

                - **命令行** `src/cli`

                | 模块 | 用途 |
                | --- | --- |
                | site | 发布 |

                <script>window.injected=true</script>

                ```sh
                ctest --preset release-win
                ```

                ```unknown-grammar
                if (x < y) return "<img src=x>";
                ```

                ```cs
                // 只输出通过校验的路径
                foreach (var path in files.Where(File.Exists))
                {
                    Console.WriteLine($"<file>{path}</file>");
                }
                ```

                ```cpp
                #include <string_view>
                constexpr std::string_view message = "Build succeeded. All targets compiled and all verification steps finished without errors.";
                """;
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
            var shell = Function("build", "bash", """{"command":"printf x >> count; while [ ! -e release ]; do sleep 0.15; done; cat release"}""");
            var read = Function("guide", "read_file", """{"path":"guide.txt"}""");
            stream = Start(0, "build", "bash") + Finish(0, shell) + Start(1, "guide") + Finish(1, read) + Completed(shell, read);
        }
        return stream;
    }

    private static string DiagnosticAnswer(string text, string effort)
    {
        var message = new
        {
            type = "message",
            id = "diagnostic",
            role = "assistant",
            content = new[] { new { type = "output_text", text, annotations = Array.Empty<object>() } }
        };
        var summary = new
        {
            type = "reasoning",
            id = "public-summary",
            encrypted_content = "not-for-display",
            summary = new[] { new { type = "summary_text", text = "已核对入口文件与请求参数。" } }
        };
        return Event(new { type = "response.output_text.delta", delta = text }) + Event(new
        {
            type = "response.completed",
            response = new
            {
                status = "completed",
                output = new object[] { summary, message },
                reasoning = new { effort = effort == "omitted" ? "low" : effort },
                usage = new
                {
                    input_tokens = 2500,
                    input_tokens_details = new { cached_tokens = 1250 },
                    output_tokens = 162,
                    output_tokens_details = new { reasoning_tokens = 87 },
                    total_tokens = 2662
                }
            }
        });
    }

    private static string EditGuide(JsonElement input)
    {
        const string patch = "*** Begin Patch\n*** Update File: guide.txt\n@@\n-The entry point is Program.cs.\n+Start at Program.cs.\n*** End Patch";
        var count = input.EnumerateArray().Count(i => i.TryGetProperty("type", out var kind) && kind.GetString() == "function_call_output");
        if (count == 0)
        {
            var first = Function("guide", "read_file", """{"path":"guide.txt"}""");
            var second = Function("project", "read_file", """{"path":"Probe.csproj"}""");
            return Start(0, "guide") + Finish(0, first) + Start(1, "project") + Finish(1, second) + Completed(first, second);
        }
        return count switch
        {
            2 => ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch })),
            3 => CommitPreview(input),
            4 => ToolStream("verify", "bash", """{"command":"printf 'guide.txt: check wording' >&2; exit 17","verify":true}"""),
            _ => Answer("## 已更新入口说明\n\n已在 `guide.txt` 标明 **Program.cs**。检查命令返回 `17`，请核对报错后再继续。")
        };
    }
}
