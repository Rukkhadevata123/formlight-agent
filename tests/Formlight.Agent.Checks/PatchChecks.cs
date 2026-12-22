using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

internal static class PatchChecks
{
    private const string Edit = "*** Begin Patch\n*** Update File: target.txt\n@@\n-base\n+first\n*** End Patch";
    private const string Test = "set -e\nmkdir -p build\ntail -n 1 target.txt > build/result\ncat build/result";

    // IDs are unique per execution. Compare only the observable content and terminal facts.
    internal sealed record Evidence(string Diff, string Bytes, string Output, string Cleanup, string Conflict);

    internal static async Task CheckLegacyAsync(IWorkspaceSession session, string root, CancellationToken token)
    {
        var preview = await session.ApplyPatchAsync(Edit, true, token);
        Expect(preview.Data is { DryRun: true, Revision: null }, "Expected a host without reviewed writes.");
        var result = await ReviewAsync(session, Edit, token);
        Expect(result.Status == ToolStatus.Failed && result.Content.Contains("cannot verify", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(root, "target.txt")) == "header\nbase\n", "Fell back to an unchecked write.");
    }

    private static async Task<ToolResult> ReviewAsync(IWorkspaceSession session, string patch,
        CancellationToken token, Action? beforeCommit = null)
    {
        var model = new RecordingModel
        {
            Respond = request =>
            {
                if (request.Number == 1)
                    return Operation("apply_patch", JsonSerializer.Serialize(new { patch }));
                if (request.Number == 2)
                {
                    beforeCommit?.Invoke();
                    return Operation("commit_patch", Commit(PreviewId(request)));
                }
                return [new TextDelta("Done."), new ResponseCompleted()];
            }
        };
        var turn = await new AgentLoop(model, WorkspaceTools.Create(session, true)).RunAsync("Edit.", token);
        Expect(turn.Status == TurnStatus.Completed, $"Reviewed edit interrupted: {turn.Error}");
        return turn.Steps[1].Exchanges.Single().Result;
    }

    internal static async Task<Evidence> RunAsync(IWorkspaceSession session, string root, CancellationToken token)
    {
        var file = Path.Combine(root, "target.txt");
        var registry = await session.ReadFileAsync("tests.list", 1, 1, token);
        Expect(registry.Data?.Content == "checks/verify.txt\n", "Could not locate the assertion.");
        var assertion = await session.ReadFileAsync(registry.Data!.Content.TrimEnd(), 2, 2, token);
        Expect(assertion.Data is { StartLine: 2, EndLine: 2, Content: "Assert.Equal(\"甲\", actual)" }, "Wrong assertion.");
        var read = await session.ReadFileAsync("target.txt", cancellationToken: token);
        Expect(read.Data?.Content == "header\nbase\n", "Wrong original content.");

        var tools = WorkspaceTools.Create(session, includePatch: true);
        var invalid = new RecordingModel([
            .. Call("preview", JsonSerializer.Serialize(new { patch = Edit }), "apply_patch"),
            .. Call("write", JsonSerializer.Serialize(new { patch = Edit }), "commit_patch"), new ResponseCompleted()
        ]);
        var rejected = await new AgentLoop(invalid, tools).RunAsync("Missing preview_id.", token);
        Expect(rejected.Status == TurnStatus.InvalidResponse, "A commit with raw patch text must reject the entire batch.");

        var preview = await session.ApplyPatchAsync(Edit, true, token);
        Expect(preview is
        {
            Status: ToolStatus.Completed, Outcome: "Completed", CallId: not null, Patch: null,
            Data: { DryRun: true, Commit: null, Statistics: { AddedLines: 1, RemovedLines: 1 } }
        }
            && File.ReadAllText(file) == read.Data!.Content, $"Preview wrote files or lost the diff: {preview}.");

        var model = new RecordingModel([
            .. Call("preview", JsonSerializer.Serialize(new { patch = Edit }), "apply_patch"),
            new ResponseCompleted()
        ], [new TextDelta("Reviewed."), new ResponseCompleted()]);
        var turn = await new AgentLoop(model, tools).RunAsync("Preview only.", token);
        Expect(turn.Status == TurnStatus.Completed && File.ReadAllText(file) == read.Data!.Content
            && JsonElement.Parse(turn.Steps[0].Exchanges.Single().Result.Content)
                .GetProperty("data").GetProperty("diff").GetString() == preview.Data!.Diff, "Model preview mismatch.");

        const string remove = "*** Begin Patch\n*** Delete File: reviewed.txt\n*** End Patch";
        var reviewedPath = Path.Combine(root, "reviewed.txt");
        File.WriteAllText(reviewedPath, "before");
        var revision = preview.Data!.Revision ?? throw new InvalidOperationException("Missing revision. Use MiniMcp 2.2.0 or later.");
        var refusal = await ReviewAsync(session, remove, token, () => File.WriteAllText(reviewedPath, "after"));
        Expect(refusal.Status == ToolStatus.Failed && File.ReadAllText(reviewedPath) == "after" &&
            refusal.Content.Contains("Conflict", StringComparison.Ordinal), "A stale revision must conflict.");
        var confirmed = await ReviewAsync(session, remove, token);
        Expect(confirmed.Status == ToolStatus.Completed && !File.Exists(reviewedPath) &&
            confirmed.CompactContent is not null, "A fresh preview must allow a verified commit.");

        var applied = await session.ApplyPatchAsync(Edit, false, token, revision);
        Expect(applied is
        {
            Status: ToolStatus.Completed, Outcome: "Completed", CallId: not null,
            Data: { DryRun: false, Commit: { State: "Committed", CleanupIncomplete: false } commit }
        }
            && commit.RunId != Guid.Empty && commit.ChangeId != Guid.Empty && applied.CallId != preview.CallId
            && applied.Data.Diff == preview.Data!.Diff, $"Commit differs from the preview: {applied}.");
        if (applied.Patch is { } receipt)
        {
            Expect(receipt.RecordVerified && receipt.ChangeId == applied.Data!.Commit!.ChangeId
                && receipt.RunId == applied.Data.Commit.RunId, "Lost the verified execution receipt.");
        }

        var command = await session.BashAsync(Test, cancellationToken: token);
        Expect(command is
        {
            Status: ToolStatus.Completed, Outcome: "Completed", Cleanup: "Complete",
            Data: { ExitCode: 0, Stdout: "first\n", Stderr: "" }
        }
            && File.ReadAllText(Path.Combine(root, "build", "result")) == "first\n", "Test did not see the edit.");

        const string conflict = "*** Begin Patch\n*** Add File: partial.txt\n+wrong\n*** Update File: target.txt\n@@\n-base\n+second\n*** End Patch";
        var failed = await session.ApplyPatchAsync(conflict, false, token);
        var final = await File.ReadAllBytesAsync(file, token);
        Expect(failed is { Status: ToolStatus.Failed, Outcome: "Conflict", Cleanup: "NotStarted", Data: null, Patch: null }
            && !File.Exists(Path.Combine(root, "partial.txt")) && final.AsSpan().SequenceEqual("header\nfirst\n"u8),
            $"Stale patch changed files: {failed}.");
        return new Evidence(applied.Data!.Diff, Convert.ToHexString(final), command.Data!.Stdout,
            command.Cleanup!, failed.Outcome!);
    }
}
