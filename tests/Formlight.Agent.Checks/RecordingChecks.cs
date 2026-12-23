using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class RecordingChecks
{
    internal static async Task RecordAndReplay()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        File.WriteAllText(Path.Combine(files.First, "guide.txt"), "session_id: keep-me-private");
        var path = Path.Combine(files.Home, "settings.json");
        await DeskFixture.ConfigureAsync(path, default);
        var service = new ResponseFixture(Answer("Previous answer."), ToolStream("external-call-id", "read_file",
            """{"path":"guide.txt"}"""), Start(0, "partial-call") + Fragment(0, "partial-call", """{"path":"partial-argument"""));
        using var http = new HttpClient(service);
        var cli = new AskCommand(http);
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] options = ["--settings", path, "--root", files.First];
        Task<int> Run(params string[] args)
        {
            return cli.RunAsync(args, output, error, default);
        }
        var store = new ConversationStore(Path.Combine(files.Home, "conversations"));
        Expect(await Run(["ask", .. options, "First"]) == 0, "First turn failed.");
        var first = store.Latest().Single();
        var id = first.ConversationId.ToString();
        Expect(first.Result.Recording is null &&
            await Run(["ask", .. options, "--record", "--resume", id, "Second"]) == 1, $"Expected interruption: {error}");
        var next = store.Latest().Single();
        var turn = next.TurnId.ToString();
        var capture = next.Result.Recording ?? throw new InvalidOperationException("Missing interrupted turn.");
        Expect(capture.Requests[0].Events.Last() is { Action: StreamAction.Result, Slot: 1, Status: ToolStatus.Completed } &&
            capture.Requests[1].Events.All(e => e.Action != StreamAction.Result), "An unconfirmed stream fabricated a receipt.");
        Expect(capture.Requests.Length == 2 && capture.Requests[0].Replay(next.Result.Steps[0]) == "Matched" &&
            capture.Requests[1].Replay(null) == "Interrupted" &&
            next.Result.Diagnostics!.Requests[0].Input!.Parts.Any(p => p.Source == InputSource.History && p.Tokens > 0),
            "Missing prior context, interrupted stream or pairing.");
        output.GetStringBuilder().Clear();
        Expect(await Run("recording", id, turn, "--settings", path) == 0, "Offline replay failed.");
        var text = output.ToString();
        Expect(text.Contains("Previous answer.", StringComparison.Ordinal) && text.Contains("[redacted]", StringComparison.Ordinal) &&
            text.Contains("Interrupted", StringComparison.Ordinal) && !text.Contains("keep-me-private", StringComparison.Ordinal) &&
            !text.Contains("partial-argument", StringComparison.Ordinal) && !text.Contains("external-call-id", StringComparison.Ordinal) &&
            !text.Contains("partial-call", StringComparison.Ordinal) && !text.Contains(service.Credential, StringComparison.Ordinal),
            "Recording contains sensitive or provider-only text.");
        Expect(await Run("recording", id, turn, "--delete", "--settings", path) == 0 &&
            await Run("recording", id, turn, "--settings", path) == 1 && service.Requests.Count == 3,
            "Deleting a recording should not rerun its requests.");
        var after = store.Latest().Single();
        Expect(after.Result.Recording is null &&
            JsonSerializer.Serialize(after) == JsonSerializer.Serialize(next with { Result = next.Result with { Recording = null } }),
            "Removing a recording changed ordinary history.");
    }
}
