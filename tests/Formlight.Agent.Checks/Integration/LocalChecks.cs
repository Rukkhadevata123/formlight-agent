using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using Formlight.Execution;

namespace Formlight.Agent.Checks.Integration;

internal static class LocalChecks
{
    internal static async Task RunAsync(CancellationToken token)
    {
        await DeskChecks.SubscriptionAsync(token);
        await EditingChecks.LargePatchBuildAsync(token);
        await EditingChecks.InterleaveAsync(token);
        await EditingChecks.CliAsync(token);
        await BudgetEvaluation.RunAsync(token);
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        var catalog = await files.CatalogAsync(token);
        await using (var host = new LocalWorkspaceHost(catalog))
        {
            await ExpectBusyAsync(files, token);
            await WorkspaceChecks.RunAsync(host, files, token);
            var session = await host.OpenAsync("alpha", "main", cancellationToken: token);
            await using (session)
                await PatchChecks.RunAsync(session, files.First, token);
            await session.DisposeAsync();
            try
            {
                await session.ReadFileAsync("guide.txt", cancellationToken: token);
                throw new InvalidOperationException("Closed session remained usable.");
            }
            catch (ObjectDisposedException) { }
            Console.WriteLine("PASS local admission, patch replay, conflict and session close");
        }

        await ResponsesChecks.AskWithWorkspace(files.Home, ["--root", files.First], token);
        var original = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = files.First;
            await ResponsesChecks.AskWithWorkspace(files.Home, [], token);
        }
        finally
        {
            Environment.CurrentDirectory = original;
        }

        var settings = Path.Combine(files.Home, "model.json");
        using var http = new HttpClient(new ResponseFixture());
        using var error = new StringWriter();
        var command = new AskCommand(http);
        await using var successor = new LocalWorkspaceHost(catalog);
        var busy = await command.RunAsync(["ask", "--root", files.First, "--settings", settings, "Question"],
            TextWriter.Null, error, token);
        Expect(busy == 1 && error.ToString().Contains("Workspace busy", StringComparison.Ordinal),
            "The CLI must report an occupied checkout before starting the model.");
        var mixed = await command.RunAsync(["ask", "--root", files.First, "--minimcp-config", settings, "Question"],
            TextWriter.Null, error, token);
        Expect(mixed == 2, "Ambiguous host selection accepted.");
        var secret = Path.Combine(files.Second, "arbitrary-file.secret");
        var privateSettings = Path.Combine(files.Home, "private-model.json");
        File.WriteAllText(secret, "dummy-fixture");
        File.WriteAllText(privateSettings, ProfileJson(new
        {
            protocol = "responses",
            endpoint = "https://provider.invalid/api",
            model = "fixture",
            apiKeyFile = secret
        }));
        var protectedRoot = await command.RunAsync(["ask", "--root", files.Second, "--settings", privateSettings, "Question"],
            TextWriter.Null, error, token);
        Expect(protectedRoot == 1 && error.ToString().Contains("protected paths", StringComparison.Ordinal)
            && !error.ToString().Contains("dummy-fixture", StringComparison.Ordinal),
            "The CLI accepted a workspace containing model credentials.");
        Console.WriteLine("PASS local ask with current or explicit directory, protected files and no fallback");
    }

    internal static async Task ExpectBusyAsync(WorkspaceFixture files, CancellationToken token)
    {
        try
        {
            await using var unexpected = new LocalWorkspaceHost(await files.CatalogAsync(token));
            throw new InvalidOperationException("A second writer acquired an occupied workspace.");
        }
        catch (WorkspaceBusyException error) when (error.Key == new WorkspaceKey("alpha", "main")) { }
    }

    internal static async Task FolioAsync(string root, CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var catalog = await WorkspaceCatalog.CreateAsync([new(new("folio"), [new(new("main"), root)])], files.History, token);
        await using var host = new LocalWorkspaceHost(catalog);
        await using var session = await host.OpenAsync("folio", "main", cancellationToken: token);
        const string question = "在 formlight-folio 里，站点发布中断后，如果用户替换了输出文件，哪个测试覆盖这件事？重试会把用户的修改覆盖掉吗？";
        const string answer = "tests/site/publication/CMakeLists.txt:21 注册 publication_restart_conflict，" +
            "第 29 行在非 Windows 平台注册 publication_restart_link_conflict。" +
            "publication_restart.cpp:75–89 的 replace_and_retry 验证重试报告 occupied，保留用户文件。";
        var model = new RecordingModel([
            .. Call("registration", """{"command":"grep -n publication_restart_conflict tests/site/publication/CMakeLists.txt"}""", "bash"),
            .. Call("variants", """{"directory":"tests/site/publication","glob":"CMakeLists.txt","query":"replace_and_retry","context_lines":3}""", "search_text"),
            new ResponseCompleted()
        ], [
            .. Call("assertions", """{"path":"tests/site/publication/publication_restart.cpp","start_line":75,"end_line":89}"""),
            new ResponseCompleted()
        ], [new TextDelta(answer), new ResponseCompleted()]);
        var turn = await new AgentLoop(model, WorkspaceTools.Create(session)).RunAsync(question, token);
        Expect(turn.Status == TurnStatus.Completed && turn.Steps[^1].Text == answer, "Folio replay interrupted.");
        var evidence = model.Requests[^1].History.SelectMany(s => s.Exchanges)
            .Select(e => JsonElement.Parse(e.Result.Content).GetProperty("data")).ToArray();
        var registration = evidence[0].GetProperty("stdout").GetString()!;
        var variants = evidence[1].GetProperty("content").GetString()!;
        var assertions = evidence[2].GetProperty("content").GetString()!;
        Expect(variants.Contains("CMakeLists.txt:21 ", StringComparison.Ordinal) &&
            variants.Contains("interrupt_retire verify_retire replace_and_retry", StringComparison.Ordinal) &&
            variants.Contains("CMakeLists.txt:29 ", StringComparison.Ordinal) && variants.Contains("if(NOT WIN32)", StringComparison.Ordinal) &&
            variants.Contains("publication_restart_link_conflict setup_renames interrupt_link verify_link replace_and_retry", StringComparison.Ordinal),
            "Missing platform-specific restart paths or incorrect source lines.");
        Expect(evidence[0].GetProperty("exitCode").GetInt32() == 0 &&
            registration.StartsWith("21:add_restart_test(publication_restart_conflict ", StringComparison.Ordinal) &&
            registration.Contains("replace_and_retry", StringComparison.Ordinal) &&
            new[] { "void replace_and_retry()", "occupied", "user replacement", "new-z.html", "keep.html", "latest.html",
                "!fs::exists(pending)" }.All(s => assertions.Contains(s, StringComparison.Ordinal)), "Missing Folio source evidence.");
        Console.WriteLine($"PASS local scripted Folio replay (bash + search_text + read_file): {answer}");
    }
}
