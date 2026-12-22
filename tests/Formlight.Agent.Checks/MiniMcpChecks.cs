using System.Net.Http.Headers;
using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

internal static class MiniMcpChecks
{
    internal static async Task RunAsync(string cli, CancellationToken token)
    {
        await using var server = new MiniMcpFixture(cli);
        await server.PrepareAsync(token);
        await server.StartAsync(token);
        var probe = new ResponseProbe();
        using var http = server.CreateHttp(probe);
        await using var client = await MiniMcpClient.ConnectAsync(server.Endpoint, http, token);
        await CheckTargetsAsync(client, token);
        await ResponsesChecks.AskWithWorkspace(server.Settings, token);
        Console.WriteLine("PASS ask with configured model, private key file and live MiniMcp tools");
        await using (var first = await client.OpenAsync("alpha", "main", "sample", cancellationToken: token))
        await using (var second = await client.OpenAsync("beta", "main", cancellationToken: token))
        {
            Expect(first.Target.Branch == "sample" && second.Target is { Branch: null, Commit: null }, "Git discovery.");
            await Task.WhenAll(WorkspaceChecks.MixedBatch(first, "甲", token), WorkspaceChecks.MixedBatch(second, "乙", token));
            Console.WriteLine("PASS MixedBatch in two workspaces on one MCP client");
            await WorkspaceChecks.InvalidBatch(first, server.First, token);
            await WorkspaceChecks.ReadAndRun(first, token);
            Console.WriteLine("PASS validation, private paths, exit code, timeout and truncation");
            await CancelAsync(client, server.First, second, token);
            Console.WriteLine("PASS queued and running cancellation, independent sessions and cleanup");
            await LostCloseAsync(client, server.First, probe, token);
            Console.WriteLine("PASS command cleanup survives a lost close_session reply");
            await CheckTransportAsync(first, probe, server.First, token);
            Console.WriteLine("PASS wrong target, invalid credential and lost Bash reply without retry");
        }
        await CheckRestartAsync(server, client, token);
        Console.WriteLine("PASS rejected stale session after listener restart and explicit rebind");
    }

    private static async Task CheckTargetsAsync(MiniMcpClient client, CancellationToken token)
    {
        foreach (var (workspace, branch) in new[] { ("absent", (string?)null), ("main", "wrong-branch") })
        {
            try
            {
                await using var unexpected = await client.OpenAsync("alpha", workspace, branch, cancellationToken: token);
                throw new InvalidOperationException("Opened an unavailable or mismatched workspace.");
            }
            catch (InvalidDataException)
            {
                // Discovery failed before opening a session.
            }
        }
    }

    private static async Task CancelAsync(MiniMcpClient client, string root, IWorkspaceSession other, CancellationToken token)
    {
        await using var active = await client.OpenAsync("alpha", "main", cancellationToken: token);
        await using var waiting = await client.OpenAsync("alpha", "main", cancellationToken: token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var running = active.BashAsync(": > started; sleep 45; : > late", cancellationToken: stop.Token);
        await WaitForStartAsync(root, "started", running, token);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var queued = waiting.BashAsync(": > queued", cancellationToken: cancel.Token);
        var peer = await other.BashAsync("cat notes.txt", cancellationToken: token);
        Expect(peer.Data is { ExitCode: 0, Stdout: "notes 乙" } && !queued.IsCompleted && !running.IsCompleted,
            "A different workspace should progress while the same workspace is busy.");

        await cancel.CancelAsync();
        var skipped = await queued;
        Expect(skipped is { Status: ToolStatus.Cancelled, Outcome: "Cancelled", Cleanup: "NotStarted", CallId: not null }
            && !running.IsCompleted, $"Queued cancellation affected another session: {skipped}.");
        await stop.CancelAsync();
        var stopped = await running;
        Expect(stopped is { Status: ToolStatus.Cancelled, Outcome: "Cancelled", Cleanup: "Complete", CallId: not null },
            $"Running command cleanup: {stopped}.");
        Expect(!File.Exists(Path.Combine(root, "queued")) && !File.Exists(Path.Combine(root, "late")),
            "Cancelled command still wrote a file.");
        try
        {
            await waiting.ReadFileAsync("guide.txt", cancellationToken: token);
            throw new InvalidOperationException("Cancellation left the closed session usable.");
        }
        catch (ObjectDisposedException)
        {
            // Cancellation is scoped to the host's session. A new turn needs a fresh binding.
        }
    }

    private static async Task WaitForStartAsync(string root, string marker, Task<WorkspaceResult<BashOutput>> running,
        CancellationToken token)
    {
        while (!File.Exists(Path.Combine(root, marker)))
        {
            if (running.IsCompleted)
                throw new InvalidOperationException($"Command stopped before signaling {marker}: {await running}.");
            await Task.Delay(20, token);
        }
    }

    private static async Task LostCloseAsync(MiniMcpClient client, string root, ResponseProbe probe, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var session = await client.OpenAsync("alpha", "main", cancellationToken: token);
        var running = session.BashAsync(": > closing; sleep 45", cancellationToken: stop.Token);
        await WaitForStartAsync(root, "closing", running, token);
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
        CancellationToken token)
    {
        probe.SwapTarget = true;
        var wrong = await session.ReadFileAsync("guide.txt", cancellationToken: token);
        Expect(wrong is { Status: ToolStatus.Unavailable, Data: null }, "Accepted data for another project.");
        probe.BadCredential = true;
        var denied = await session.BashAsync(": > denied", cancellationToken: token);
        probe.BadCredential = false;
        Expect(denied is { Status: ToolStatus.Unavailable, CallId: null } && !File.Exists(Path.Combine(root, "denied")),
            $"Authentication failure not recognized: {denied}.");

        var model = new RecordingModel([
            .. Call("write", """{"command":"printf x >> once"}""", "bash"),
            .. Call("later", """{"command":": > later"}""", "bash"), new ResponseCompleted()
        ]);
        probe.DropNextReply = true;
        var turn = await new AgentLoop(model, WorkspaceTools.Create(session)).RunAsync("Test reply loss.", token);
        Expect(turn.Status == TurnStatus.Interrupted && model.Requests.Count == 1 &&
            turn.Steps.Single().Exchanges is [
            { Call.Id: "write", Result.Status: ToolStatus.Uncertain },
            { Call.Id: "later", Result.Status: ToolStatus.Skipped }
            ], "An unknown side effect must stop the turn.");
        Expect(File.ReadAllText(Path.Combine(root, "once")) == "x" && !File.Exists(Path.Combine(root, "later")),
            "A command was retried or dispatched after reply loss.");
    }

    private static async Task CheckRestartAsync(MiniMcpFixture server, MiniMcpClient client, CancellationToken token)
    {
        var stale = await client.OpenAsync("alpha", "main", cancellationToken: token);
        await server.StartAsync(token);
        var rejected = await stale.BashAsync(": > stale", cancellationToken: token);
        Expect(rejected is { Outcome: "Rejected", Cleanup: "NotStarted" }
            && !File.Exists(Path.Combine(server.First, "stale")), "Replayed with a stale handle.");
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
    }

    // Inject failures around a real HTTP exchange, after the server has acted for lost replies.
    private sealed class ResponseProbe : DelegatingHandler
    {
        internal bool SwapTarget { get; set; }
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
            return response;
        }
    }
}
