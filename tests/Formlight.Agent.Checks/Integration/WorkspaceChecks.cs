using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;

namespace Formlight.Agent.Checks.Integration;

// Exercise both hosts with the same inputs and assertions.
internal static class WorkspaceChecks
{
    internal static async Task RunAsync(IWorkspaceHost client, WorkspaceFixture files, CancellationToken token, bool legacy = false)
    {
        await CheckTargetsAsync(client, token);
        await using var first = await client.OpenAsync("alpha", "main", "sample", cancellationToken: token);
        await using var second = await client.OpenAsync("beta", "main", cancellationToken: token);
        Expect(first.Target.Branch == "sample" && second.Target is { Branch: null, Commit: null }, "Git discovery.");
        await Task.WhenAll(MixedBatch(first, "甲", token), MixedBatch(second, "乙", token));
        Console.WriteLine("PASS MixedBatch in two workspaces on one host");
        if (!legacy)
        {
            await SearchAsync(first, files.First, token);
            Console.WriteLine("PASS workspace file discovery, current-source search, selection, bounds and cancellation");
        }
        await InvalidBatch(first, files.First, token);
        await ReadAndRun(first, client is LocalWorkspaceHost, token);
        Console.WriteLine("PASS validation, private paths, exit code, timeout and truncation");
        await CancelAsync(client, files.First, second, token);
        Console.WriteLine("PASS queued and running cancellation, independent sessions and cleanup");
    }

    private static async Task SearchAsync(IWorkspaceSession session, string root, CancellationToken token)
    {
        const string path = "sub/说明 文档.cs";
        File.WriteAllText(Path.Combine(root, path), "header\r\nNeedle42\r\nend\nneedle87");
        File.WriteAllText(Path.Combine(root, "sub", "big.cs"), new string('a', 262145));
        File.WriteAllText(Path.Combine(root, "sub", ".hidden.cs"), "needle12");
        var files = await session.FindFilesAsync(new("sub", Glob: "*.cs", MaxDepth: 0), token);
        Expect(files is
        {
            Status: ToolStatus.Completed, CallId: not null,
            Data: { Paths: [path], Skipped: 1, ScanLimited: false, Truncated: false }
        }, $"Unexpected candidates: {files}");
        var found = await session.SearchTextAsync(new(@"^needle\d+", "sub", "*.cs", Regex: true,
            CaseSensitive: false, ContextLines: 1, Limit: 1), token);
        Expect(found is
        {
            Status: ToolStatus.Completed, CallId: not null, Data:
            {
                Truncated: true, ScanLimited: false,
                Matches: [{ Path: path, Line: 2, StartLine: 1, Clipped: false } hit]
            }
        } && found.CallId != files.CallId &&
            hit.Content.Contains("header", StringComparison.Ordinal) && hit.Content.Contains("end", StringComparison.Ordinal),
            $"Lost match location, context or truncation: {found}");
        var preview = await Hosting.SourceReference.Parse(path + ":2").ReadAsync(session, token);
        Expect(preview.Text == "Needle42\n", "Search result and source preview disagree.");
        var none = await session.SearchTextAsync(new("needle.", Glob: "sub/说明*.cs"), token);
        Expect(none.Data is { Matches.Length: 0, Skipped: 0, ScanLimited: false, Truncated: false },
            "A literal miss was reported as incomplete or matched a regular expression.");
        var cancelled = new CancellationToken(canceled: true);
        try
        {
            await session.SearchTextAsync(new("needle"), cancelled);
            throw new InvalidOperationException("Search ignored cancellation.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
    }

    private static async Task CheckTargetsAsync(IWorkspaceHost client, CancellationToken token)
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

    private static async Task CancelAsync(IWorkspaceHost client, string root, IWorkspaceSession other, CancellationToken token)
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

    internal static async Task WaitForStartAsync<T>(string root, string marker, Task<T> running,
        CancellationToken token)
    {
        while (!File.Exists(Path.Combine(root, marker)))
        {
            if (running.IsCompleted)
                throw new InvalidOperationException($"Command stopped before signaling {marker}: {await running}.");
            await Task.Delay(20, token);
        }
    }

    internal static async Task MixedBatch(IWorkspaceSession session, string label, CancellationToken token)
    {
        var model = new RecordingModel(
            [
                .. Call("guide", """{"path":"guide.txt","start_line":2,"end_line":2}"""),
                .. Call("draft", """{"path":"draft.txt"}"""),
                .. Call("notes", """{"path":"notes.txt"}"""),
                new ResponseCompleted()
            ],
            [new TextDelta("Checked."), new ResponseCompleted()]);
        var turn = await new AgentLoop(model, WorkspaceTools.Create(session)).RunAsync("Check the files.", token);
        Expect(turn.Status == TurnStatus.Completed && model.Requests.Count == 2, $"Read replay: {turn.Status} {turn.Error}");
        var followUp = model.Requests[1];
        Expect(followUp.Tools.Select(t => t.Name).SequenceEqual(WorkspaceFixture.AskTools),
            "Host tools exposed to the model.");
        var results = followUp.History.Single().Exchanges;
        Expect(results is [
        { Call.Id: "guide", Result.Status: ToolStatus.Completed },
        { Call.Id: "draft", Result.Status: ToolStatus.Failed },
        { Call.Id: "notes", Result.Status: ToolStatus.Completed }
        ], "Mixed results lost or reordered.");
        var replies = results.Select(r => JsonElement.Parse(r.Result.Content)).ToArray();
        Expect(replies.Select(r => r.GetProperty("callId").GetGuid()).Distinct().Count() == 3, "Missing call IDs.");
        var guide = replies[0].GetProperty("data");
        Expect(guide.GetProperty("content").GetString() == label + "\r\n" &&
            guide.GetProperty("startLine").GetInt32() == 2 && guide.GetProperty("endLine").GetInt32() == 2 &&
            guide.GetProperty("totalLines").GetInt32() == 3, "Wrong binding or line range.");
        Expect(replies[1].GetProperty("outcome").GetString() == "Failed" &&
            replies[1].GetProperty("cleanup").GetString() == "NotStarted" &&
            replies[1].GetProperty("error").GetString()!.Contains("does not exist", StringComparison.Ordinal),
            "Missing failure metadata.");
        Expect(replies[2].GetProperty("data").GetProperty("content").GetString() == $"notes {label}",
            "Lost the last read.");
        Expect(results.All(r => !r.Result.Content.Contains("session_id", StringComparison.Ordinal)), "Leaked handle.");
    }

    internal static async Task InvalidBatch(IWorkspaceSession session, string root, CancellationToken token)
    {
        string[] invalid =
        [
            """{"command":"exit","project_id":"beta"}""", """{"command":"exit","workspace_id":"other"}""",
            """{"command":"exit","session_id":"fake"}""", """{"command":"exit","timeout_seconds":601}""",
            """{"command":"exit","timeout_seconds":0}""", """{"command":"exit","workdir":null}""",
            """{"command":"exit","workdir":"/"}""", """{"command":"exit","workdir":"C:/"}""",
            """{"command":"exit","command":"other"}""", """{"command":"\u0000"}""", """{"command":42}""",
            JsonSerializer.Serialize(new { command = new string('甲', 22000) })
        ];
        foreach (var arguments in invalid)
        {
            var model = new RecordingModel([
                .. Call("prefix", """{"command":": > prefix"}""", "bash"),
                .. Call("bad", arguments, "bash"), new ResponseCompleted()
            ], [new TextDelta("Rejected."), new ResponseCompleted()]);
            var turn = await new AgentLoop(model, WorkspaceTools.Create(session)).RunAsync("Test validation.", token);
            var timeout = arguments.Contains("timeout_seconds", StringComparison.Ordinal);
            Expect((timeout ? turn.Status == TurnStatus.Completed && turn.Steps[0].Exchanges is
                [{ Result.Status: ToolStatus.Skipped }, { Result.Status: ToolStatus.InvalidArguments }]
                : turn.Status == TurnStatus.InvalidResponse) && !File.Exists(Path.Combine(root, "prefix")),
                "Invalid Bash batch was dispatched.");
        }
    }

    private static async Task ReadAndRun(IWorkspaceSession session, bool local, CancellationToken token)
    {
        var rejected = await session.ReadFileAsync(".env", cancellationToken: token);
        Expect(rejected is { Status: ToolStatus.Failed, Outcome: "Rejected", Data: null, CallId: not null }
            && !rejected.Error!.Contains("PRIVATE", StringComparison.Ordinal), "Private file exposed.");
        var large = await session.ReadFileAsync("large.txt", cancellationToken: token);
        Expect(large.Data is { Content.Length: 16000, Truncated: true }, "Read truncation missing.");

        var model = new RecordingModel([
            .. Call("build", """{"command":"test -f ../notes.txt || exit 9; printf out; printf err >&2; exit 7","workdir":"sub"}""", "bash"),
            .. Call("timeout", """{"command":"printf before; sleep 20; printf late","timeout_seconds":2}""", "bash"),
            .. Call("large", """{"command":"printf '%020000d' 1"}""", "bash"), new ResponseCompleted()
        ], [new ResponseCompleted()]);
        var turn = await new AgentLoop(model, WorkspaceTools.Create(session)).RunAsync("Check the command results.", token);
        Expect(turn.Status == TurnStatus.Completed, $"Command replay: {turn.Status} {turn.Error}");
        var calls = model.Requests[1].History.Single().Exchanges;
        var data = calls.Select(r => JsonElement.Parse(r.Result.Content)).ToArray();
        Expect(data.All(r => r.GetProperty("cleanup").GetString() == "Complete"), "Unconfirmed cleanup.");
        var result = data[0].GetProperty("data");
        Expect(data[0].GetProperty("outcome").GetString() == "Completed" &&
            result.GetProperty("exitCode").GetInt32() == 7 && result.GetProperty("stdout").GetString() == "out" &&
            result.GetProperty("stderr").GetString() == "err", "Nonzero exit or split streams lost.");
        var timeout = data[1].GetProperty("data");
        Expect(calls[1].Result.Status == ToolStatus.Failed && data[1].GetProperty("outcome").GetString() == "TimedOut" &&
            timeout.GetProperty("timedOut").GetBoolean() && timeout.GetProperty("exitCode").ValueKind == JsonValueKind.Null &&
            timeout.GetProperty("stdout").GetString() == "before", "Timeout lost partial output.");
        var output = data[2].GetProperty("data");
        var captured = output.TryGetProperty("captureIncomplete", out var incomplete);
        Expect(output.GetProperty("outputTruncated").GetBoolean() && captured == local && (!local || !incomplete.GetBoolean()) &&
            output.GetProperty("stdout").GetString()!.Length == (local ? 20000 : 16000),
            "Command truncation missing.");
    }
}
