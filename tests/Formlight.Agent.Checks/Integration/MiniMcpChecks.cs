using System.Net.Http.Headers;
using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.MiniMcp;
using Formlight.Agent.Tools.Local;

namespace Formlight.Agent.Checks.Integration;

internal static class MiniMcpChecks
{
    internal static async Task RunAsync(string cli, bool legacy, CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        await using var server = new MiniMcpFixture(cli, files);
        server.Prepare();
        await server.StartAsync(token);
        var probe = new ResponseProbe();
        using var http = server.CreateHttp(probe);
        await using var client = await MiniMcpClient.ConnectAsync(server.Endpoint, http, token);
        await LocalChecks.ExpectBusyAsync(files, token);
        if (!legacy)
        {
            await ResponsesChecks.AskWithWorkspace(files.Home,
                ["--project", "alpha", "--workspace", "main", "--minimcp-config", server.Settings], token);
            Console.WriteLine("PASS ask with configured model, private key file and live MiniMcp tools");
        }
        await WorkspaceChecks.RunAsync(client, files, token, legacy);
        var conversations = new ConversationStore(Path.Combine(files.Home, "transport"));
        await using (var first = await client.OpenAsync("alpha", "main", cancellationToken: token))
        {
            if (legacy)
            {
                await PatchChecks.CheckLegacyAsync(first, files.First, token);
                Console.WriteLine("PASS legacy MiniMcp preview without revision cannot authorize a commit");
                return;
            }
            using var reference = new WorkspaceFixture();
            await reference.PrepareAsync(token);
            await using var localHost = new LocalWorkspaceHost(await reference.CatalogAsync(token));
            await using var local = await localHost.OpenAsync("alpha", "main", cancellationToken: token);
            var expected = await PatchChecks.RunAsync(local, reference.First, token);
            var actual = await PatchChecks.RunAsync(first, files.First, token);
            Expect(expected == actual, "Different patch, test output or file bytes across adapters.");
            Console.WriteLine("PASS identical local and MiniMcp version-checked edits, stale conflicts and test results");
            await CheckImagesAsync(local, reference.First, first, files.First, probe, token);
            Console.WriteLine("PASS identical local and MiniMcp read_image metadata, bytes, path check and rejections");
            var envResult = await first.BashAsync(@"env -0 | tr '\n\0' ' \n'", cancellationToken: token);
            Expect(envResult is { Status: ToolStatus.Completed, Outcome: "Completed", Cleanup: "Complete", Data.ExitCode: 0 },
                $"MiniMcp environment probe failed: {envResult}");
            JobChecks.ExpectShellEnvironment(envResult.Data!.Stdout, files.First, MiniMcpFixture.EnvProbeKey, server.WindowsEnvironment);
            Console.WriteLine("PASS MiniMcp Bash preserves Windows system directories and filters probe");
            await LostCloseAsync(client, files.First, probe, token);
            Console.WriteLine("PASS command cleanup survives a lost close_session reply");
            await CheckTransportAsync(first, probe, files.First, conversations, token);
            Console.WriteLine("PASS wrong target, invalid credential and lost replies without retry");
        }
        await GuidanceChecks.RemoteAsync(files, server.Settings, token);
        Console.WriteLine("PASS MiniMcp project rules, skill precedence, references and host-owned global skills");
        await CheckRestartAsync(server, client, files.First, conversations, token);
        Console.WriteLine("PASS rejected stale session after listener restart and explicit rebind");
    }

    private static async Task CheckImagesAsync(IWorkspaceSession local, string localRoot,
        IWorkspaceSession remote, string remoteRoot, ResponseProbe probe, CancellationToken token)
    {
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(Path.Combine(localRoot, "sample.png"), png, token);
        await File.WriteAllBytesAsync(Path.Combine(remoteRoot, "sample.png"), png, token);

        var localRead = await local.ReadImageAsync("sample.png", token);
        var remoteRead = await remote.ReadImageAsync("./sample.png", token);
        Expect(localRead.Status == ToolStatus.Completed && remoteRead.Status == ToolStatus.Completed &&
            localRead.Data is { } localImg && remoteRead.Data is { } remoteImg &&
            localImg.Metadata == remoteImg.Metadata && localImg.Bytes.Span.SequenceEqual(remoteImg.Bytes.Span),
            "Local and MiniMcp read_image returned inconsistent metadata or bytes.");

        probe.SwapImagePath = true;
        var swapped = await remote.ReadImageAsync("sample.png", token);
        Expect(swapped is { Status: ToolStatus.Unavailable, Data: null },
            "MiniMcp read_image accepted metadata for a different relative path.");

        var localBad = await local.ReadImageAsync("guide.txt", token);
        var remoteBad = await remote.ReadImageAsync("guide.txt", token);
        Expect(localBad is { Status: ToolStatus.Failed, Outcome: "Rejected", Data: null } &&
            remoteBad is { Status: ToolStatus.Failed, Outcome: "Rejected", Data: null },
            "Non-image rejection differed between local and MiniMcp.");
    }

    private static async Task LostCloseAsync(MiniMcpClient client, string root, ResponseProbe probe, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = await client.OpenAsync("alpha", "main", cancellationToken: token);
        var running = session.BashAsync(": > closing; sleep 45", cancellationToken: stop.Token);
        await WorkspaceChecks.WaitForStartAsync(root, "closing", running, token);
        probe.DropNextReply = true;
        await stop.CancelAsync();
        var result = await running;
        try
        {
            await session.DisposeAsync();
            throw new InvalidOperationException("A lost close reply was reported as a successful close.");
        }
        catch (HttpRequestException)
        {
            Expect(result is { Status: ToolStatus.Cancelled, Outcome: "Cancelled", Cleanup: "Complete" },
                $"Lost verified command result when close failed: {result}.");
        }
    }

    private static async Task CheckTransportAsync(IWorkspaceSession session, ResponseProbe probe, string root,
        ConversationStore conversations, CancellationToken token)
    {
        probe.SwapTarget = true;
        var wrong = await session.ReadFileAsync("guide.txt", cancellationToken: token);
        Expect(wrong is { Status: ToolStatus.Unavailable, Data: null }, "Accepted data for another project.");
        probe.BadCredential = true;
        var denied = await session.BashAsync(": > denied", cancellationToken: token);
        probe.BadCredential = false;
        Expect(denied is { Status: ToolStatus.Unavailable, CallId: null } && !File.Exists(Path.Combine(root, "denied")),
            $"Authentication failure not recognized: {denied}.");

        const string patch = "*** Begin Patch\n*** Add File: applied.txt\n+once\n*** End Patch";
        var preview = await session.ApplyPatchAsync(patch, true, token);
        var revision = preview.Data?.Revision ?? throw new InvalidOperationException("Missing revision before reply loss.");
        probe.DropNextReply = true;
        var lost = await session.ApplyPatchAsync(patch, false, token, revision);
        Expect(lost is { Status: ToolStatus.Uncertain, CallId: null, Patch: null }
            && File.ReadAllText(Path.Combine(root, "applied.txt")) == "once\n",
            "A committed patch with a lost reply must stay unconfirmed.");

        var model = new RecordingModel([
            .. Call("write", """{"command":"printf x >> once","verify":true}""", "bash"),
            .. Call("later", """{"command":": > later"}""", "bash"), new ResponseCompleted()
        ]);
        probe.DropNextReply = true;
        using var current = conversations.Begin(session.Target, "Test reply loss.");
        var turn = await new AgentLoop(model, WorkspaceTools.Create(session)).RunAsync(current, token);
        Expect(turn.Status == TurnStatus.Interrupted && model.Requests.Count == 1 &&
            turn.Evidence is { Passed: 0, Pending: 1, Skipped: 1 } &&
            turn.Steps.Single().Exchanges is [
            { Call.Id: "write", Result.Status: ToolStatus.Uncertain },
            { Call.Id: "later", Result.Status: ToolStatus.Skipped }
            ], "An unknown side effect must stop the turn.");
        Expect(File.ReadAllText(Path.Combine(root, "once")) == "x" && !File.Exists(Path.Combine(root, "later")),
            "A command was retried or dispatched after reply loss.");
    }

    private static async Task CheckRestartAsync(MiniMcpFixture server, MiniMcpClient client, string root,
        ConversationStore conversations, CancellationToken token)
    {
        var stale = await client.OpenAsync("alpha", "main", cancellationToken: token);
        await server.StartAsync(token);
        var rejected = await stale.BashAsync(": > stale", cancellationToken: token);
        Expect(rejected is { Outcome: "Rejected", Cleanup: "NotStarted" }
            && !File.Exists(Path.Combine(root, "stale")), "Replayed with a stale handle.");
        try
        {
            await stale.DisposeAsync();
            throw new InvalidOperationException("Reported successful close of a stale session.");
        }
        catch (InvalidDataException)
        {
            // The new process cannot confirm closure of an unknown handle.
        }
        await using var fresh = await client.OpenAsync("alpha", "main", cancellationToken: token);
        Expect((await fresh.ReadFileAsync("notes.txt", cancellationToken: token)).Data?.Content == "notes 甲",
            "Explicit rebind failed.");

        var previous = conversations.Latest().Single();
        var id = previous.ConversationId;
        Expect(previous.NeedsReview, "Lost an unverified command across server restart.");
        ConversationChecks.Reject(() => conversations.Begin(fresh.Target, "next", resume: id, reviewedTurn: previous.TurnId));
        ConversationChecks.Reject(() => conversations.Begin(fresh.Target, "next", resume: id, confirmWorkspace: true));
        using var next = conversations.Begin(fresh.Target, "Check once.", resume: id,
            reviewedTurn: previous.TurnId, confirmWorkspace: true);
        var model = new RecordingModel([.. Call("read", """{"path":"once"}"""), new ResponseCompleted()],
            [new TextDelta("Verified."), new ResponseCompleted()]);
        var result = await new AgentLoop(model, WorkspaceTools.Create(fresh)).RunAsync(next, token);
        Expect(result.Status == TurnStatus.Completed && File.ReadAllText(Path.Combine(root, "once")) == "x" &&
            model.Requests[0].Context.Facts.Contains("Uncertain", StringComparison.Ordinal) &&
            !File.Exists(Path.Combine(root, "later")), "Changed or replayed uncertain work after rebinding.");
    }

    // Inject failures around a real HTTP exchange, after the server has acted for lost replies.
    private sealed class ResponseProbe : DelegatingHandler
    {
        internal bool SwapTarget { get; set; }
        internal bool SwapImagePath { get; set; }
        internal bool DropNextReply { get; set; }
        internal bool BadCredential { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (BadCredential)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "invalid");
            var drop = DropNextReply;
            DropNextReply = false;
            var response = await base.SendAsync(request, token);
            if (drop)
            {
                using (response)
                {
                    await response.Content.LoadIntoBufferAsync(token);
                    throw new HttpRequestException("Lost reply.");
                }
            }
            if (SwapTarget)
            {
                SwapTarget = false;
                using var original = response.Content;
                var content = await original.ReadAsStringAsync(token);
                response.Content = new StringContent(content.Replace("alpha", "beta", StringComparison.Ordinal), Encoding.UTF8);
                response.Content.Headers.ContentType = original.Headers.ContentType;
            }
            if (SwapImagePath)
            {
                SwapImagePath = false;
                using var original = response.Content;
                var content = await original.ReadAsStringAsync(token);
                response.Content = new StringContent(content.Replace("sample.png", "other.png", StringComparison.Ordinal), Encoding.UTF8);
                response.Content.Headers.ContentType = original.Headers.ContentType;
            }
            return response;
        }
    }
}
