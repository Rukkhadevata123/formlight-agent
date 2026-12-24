using System.Text;
using System.Text.Json;
using Formlight.Agent.Hosting;
using Formlight.Agent.Web.Hosting;
using Formlight.Execution;
using Formlight.Execution.Patching;
using static Formlight.Agent.Checks.Fixtures.DeskFixture;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class WorkbenchChecks
{
    internal const string MultiPatch = """
        *** Begin Patch
        *** Add File: added.txt
        +new
        *** Update File: modify.txt
        @@
        -before
        +after
        *** Update File: move.txt
        *** Move to: moved.txt
        @@
        -move before
        +move after
        *** Delete File: delete.txt
        *** End Patch
        """;

    internal static async Task RestoreRecordedPatch(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var root = files.First;
        File.WriteAllBytes(Path.Combine(root, "modify.txt"), [.. Encoding.UTF8.GetPreamble(), .. "before\r\n"u8]);
        File.WriteAllBytes(Path.Combine(root, "move.txt"), "move before\r\n"u8);
        File.WriteAllBytes(Path.Combine(root, "delete.txt"), "remove me"u8);
        var paths = new[] { "modify.txt", "move.txt", "delete.txt" };
        var before = paths.ToDictionary(p => p, p => File.ReadAllBytes(Path.Combine(root, p)));
        var calls = 0;
        var transport = new ResponseFixture
        {
            Respond = body => calls++ switch
            {
                0 => ToolStream("preview", "apply_patch", JsonSerializer.Serialize(new { patch = MultiPatch })),
                1 => CommitPreview(body.GetProperty("input")),
                _ => Answer("Four operations committed.")
            }
        };
        await using var desk = Open(options, transport, token);
        var id = await desk.StartAsync(new("Make changes", "local", options.Providers.Choices().Single(), true, null, null, false));
        await FinishedAsync(desk, id, token);
        var turn = options.Home.Store.Recent(id).First();
        var receipt = turn.Result.Steps.SelectMany(step => step.Exchanges).Single(e => e.Call.Name == "commit_patch");
        var data = JsonDocument.Parse(receipt.Result.Content).RootElement.GetProperty("data").Deserialize<PatchApplyResult>(JsonSerializerOptions.Web)!;
        Expect(data is { Commit.State: "Committed", Changes.Length: 4 } &&
            File.Exists(Path.Combine(root, "added.txt")) && File.Exists(Path.Combine(root, "moved.txt")) &&
            !File.Exists(Path.Combine(root, "move.txt")) && !File.Exists(Path.Combine(root, "delete.txt")), "The fixture patch did not commit all operations.");
        var change = data.Commit!.ChangeId;
        var stale = await desk.ReviewPatchAsync(turn.Location, change, token);
        Expect(stale.CanRestore && stale.Preview.Diff is { Length: > 0 } && stale.Preview.Changes.Length == 4, "Missing complete inverse preview.");
        await RejectAsync(() => desk.ReviewPatchAsync(turn.Location, Guid.NewGuid(), token));
        var modified = Path.Combine(root, "modify.txt");
        var installed = File.ReadAllBytes(modified);
        File.WriteAllText(modified, "external");
        await RejectAsync(() => desk.RestorePatchAsync(stale));
        Expect(File.ReadAllText(modified) == "external" && File.Exists(Path.Combine(root, "added.txt")), "Stale recovery overwrote an external edit.");
        await RejectAsync(() => desk.RestorePatchAsync(stale));
        var blocked = await desk.ReviewPatchAsync(turn.Location, change, token);
        Expect(!blocked.CanRestore && !blocked.Preview.Blockers.IsEmpty, "Conflicting record was executable.");
        File.WriteAllBytes(modified, installed);

        var valid = await desk.ReviewPatchAsync(turn.Location, change, token);
        var checkout = options.Workspaces.Find("local")!;
        await using (var active = await checkout.Slot!.AcquireAsync(token))
        {
            try
            {
                await desk.RestorePatchAsync(valid);
                throw new InvalidOperationException("Recovery raced an existing workspace user.");
            }
            catch (WorkspaceBusyException) { }
        }
        var ticket = await desk.ReviewPatchAsync(turn.Location, change, token);
        var history = JsonSerializer.Serialize(options.Home.Store.At(id, turn.Sequence));
        var restored = await desk.RestorePatchAsync(ticket);
        Expect(restored.SourceChangeId == change && restored.ChangeId != change && restored.State == "Committed" && !restored.CleanupIncomplete,
            "Recovery did not return a new verified record.");
        foreach (var path in paths)
            Expect(before[path].SequenceEqual(File.ReadAllBytes(Path.Combine(root, path))), $"Original bytes not restored: {path}.");
        Expect(!File.Exists(Path.Combine(root, "added.txt")) && !File.Exists(Path.Combine(root, "moved.txt")) &&
            JsonSerializer.Serialize(options.Home.Store.At(id, turn.Sequence)) == history, "Recovery changed history or left added paths.");
        await RejectAsync(() => desk.RestorePatchAsync(ticket));
        var again = await desk.ReviewPatchAsync(turn.Location, change, token);
        Expect(!again.CanRestore, "Already restored patch was offered again.");
        Expect(transport.Requests.Count == 3, "Recovery called a model.");
    }

    internal static async Task DiagnosticNavigation(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var options = await ConfigureLocalAsync(files, token);
        var root = files.First;
        Directory.CreateDirectory(Path.Combine(root, "src space"));
        const string file = "src space/Sample.cs";
        const string before = "public class Sample { public int Value => missing; }";
        const string after = "public class Sample { public int Value => 42; }";
        File.WriteAllText(Path.Combine(root, file), before + "\n");
        File.WriteAllText(Path.Combine(root, "Sample.csproj"),
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(root, ".env"), "private");
        const string command = "dotnet build Sample.csproj --nologo --disable-build-servers -p:NuGetAudit=false -p:RestoreSources=. -o build";
        var args = JsonSerializer.Serialize(new { command, timeout_seconds = 60, verify = true });
        var transport = new ResponseFixture(ToolStream("build", "bash", args), Answer("Compilation failed."));
        await using var desk = Open(options, transport, token);
        var choice = options.Providers.Choices().Single();
        var id = await desk.StartAsync(new("Build", "local", choice, true, null, null, false));
        await FinishedAsync(desk, id, token);
        var turn = options.Home.Store.Recent(id).First();
        var result = turn.Result.Steps[0].Exchanges[0].Result;
        using var doc = JsonDocument.Parse(result.Content);
        var data = doc.RootElement.GetProperty("data");
        var log = data.GetProperty("stdout").GetString() + "\n" + data.GetProperty("stderr").GetString();
        Expect(data.GetProperty("exitCode").GetInt32() != 0 && log.Contains("CS0103", StringComparison.Ordinal), "Fixture compilation unexpectedly succeeded.");
        var checkout = options.Workspaces.Find("local")!;
        var hits = await WorkspaceFiles.DiagnosticsAsync(checkout, turn.Target, ".", log, token);
        Expect(hits.Any(d => d.Path == file && d.Line == 1 && d.Column.HasValue && d.Severity == "error" &&
            d.Message.Contains("CS0103", StringComparison.Ordinal)), "Real Roslyn output did not resolve to the source.");
        var source = await WorkspaceFiles.ReadAsync(checkout, SourceReference.Parse(hits.First(d => d.Path == file).Citation), token, true, turn.Target);
        Expect(source.Text.TrimEnd() == before && source.Location.Start == 1, "Diagnostic opened the wrong source.");
        var extra = $"src space/Sample.cs:1:12: warning: test\nCMake Error at src space/Sample.cs:1 (message):\n.env:1:1: error: private\n../outside.cs:1:1: error: outside\nmissing.cs:1:1: error: missing\n{file}:999:1: error: invalid";
        var parsed = await WorkspaceFiles.DiagnosticsAsync(checkout, turn.Target, ".", extra, token);
        Expect(parsed.Length == 2 && parsed.All(d => d.Path == file && d.Line == 1) &&
            parsed.Any(d => d.Severity == "warning" && d.Column == 12), "Clang/CMake or path verification failed.");
        Expect((await WorkspaceFiles.DiagnosticsAsync(checkout, turn.Target with { DirectoryId = "wrong" }, ".", extra, token)).Length == 0,
            "Wrong workspace resolved a diagnostic.");
        var tree = await WorkspaceFiles.BrowseAsync(checkout, "src space", token);
        Expect(tree.Paths is [file], "On-demand directory listing failed.");

        File.WriteAllText(Path.Combine(root, file), after + "\n");
        var verify = new ResponseFixture(ToolStream("rebuild", "bash", args), Answer("Compilation succeeded."));
        await using var verifyDesk = Open(options, verify, token);
        await verifyDesk.StartAsync(new("Rebuild", "local", choice, true, id, turn.TurnId, false));
        await FinishedAsync(verifyDesk, id, token);
        var fixedTurn = options.Home.Store.Recent(id).First();
        Expect(fixedTurn.Result.Evidence is { Passed: 1 } && File.Exists(Path.Combine(root, "build", "Sample.dll")),
            "Fixed source did not compile.");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted an invalid recovery request.");
    }
}
