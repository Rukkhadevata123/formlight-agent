using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

// Replay these inputs unchanged against the in-process adapter when it is available.
internal static class WorkspaceChecks
{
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
        Expect(followUp.Tools is [{ Name: "read_file" }, { Name: "bash" }], "Host tools exposed to the model.");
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
            ]);
            var turn = await new AgentLoop(model, WorkspaceTools.Create(session)).RunAsync("Test validation.", token);
            Expect(turn.Status == TurnStatus.InvalidResponse && !File.Exists(Path.Combine(root, "prefix")),
                "Invalid Bash batch was dispatched.");
        }
    }

    internal static async Task ReadAndRun(IWorkspaceSession session, CancellationToken token)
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
        Expect(output.GetProperty("outputTruncated").GetBoolean() && output.GetProperty("stdout").GetString()!.Length == 16000,
            "Command truncation missing.");
    }
}
