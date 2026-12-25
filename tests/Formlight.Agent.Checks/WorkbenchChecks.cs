using System.Text;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Web.Components.Transcript;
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
        Expect(tree is { Directories: [], Files: [var listed], Truncated: false } && listed == file,
            "On-demand directory listing failed.");

        File.WriteAllText(Path.Combine(root, file), after + "\n");
        var verify = new ResponseFixture(ToolStream("rebuild", "bash", args), Answer("Compilation succeeded."));
        await using var verifyDesk = Open(options, verify, token);
        await verifyDesk.StartAsync(new("Rebuild", "local", choice, true, id, turn.TurnId, false));
        await FinishedAsync(verifyDesk, id, token);
        var fixedTurn = options.Home.Store.Recent(id).First();
        Expect(fixedTurn.Result.Evidence is { Passed: 1 } && File.Exists(Path.Combine(root, "build", "Sample.dll")),
            "Fixed source did not compile.");
    }

    internal static async Task SourceBrowserCoordination(CancellationToken token)
    {
        // 1. Overlapping slow preview vs fast preview / directory switch / back-to-list discards stale results and errors.
        var target = new Formlight.Agent.Core.WorkspaceBinding("local", "main", "main", null, "local", "dir");
        SourcePreview MakePreview(string path, string content)
        {
            return new(target, new(path), new(path, 1, 1, 1, false, content), null);
        }

        var slowGate = new TaskCompletionSource<SourcePreview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowErrorGate = new TaskCompletionSource<SourcePreview>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowCancelled = false;
        var slowErrorCancelled = false;
        using var browser = new Formlight.Agent.Web.Components.Composition.SourceBrowserState(
            picking: false,
            browse: (dir, _) => Task.FromResult(dir == "."
                ? new DirectoryListing(["a"], [], 0, false, false)
                : new DirectoryListing([], [$"{dir}/leaf.cs"], 0, false, false)),
            discover: (name, _) => Task.FromResult(new FileMatches(name.Length == 0 ? [] : [$"src/{name}"], 0, false, false)),
            read: (path, ct) =>
            {
                if (path == "slow.cs")
                {
                    ct.Register(() => slowCancelled = true);
                    return slowGate.Task;
                }
                if (path == "slow-fail.cs")
                {
                    ct.Register(() => slowErrorCancelled = true);
                    return slowErrorGate.Task;
                }
                return Task.FromResult(MakePreview(path, "fast content"));
            });

        var slowRead = browser.PreviewAsync("slow.cs");
        var fastRead = browser.PreviewAsync("fast.cs");
        await fastRead;
        Expect(slowCancelled && browser.Preview?.File.Path == "fast.cs" && !browser.Busy,
            "Newer preview did not cancel older read or finish cleanly.");
        slowGate.SetResult(MakePreview("slow.cs", "stale content"));
        await slowRead;
        Expect(browser.Preview?.File.Path == "fast.cs" && browser.Error is null,
            "Stale preview result overwrote newer preview.");

        // Slow failing read followed by BackToList / BrowseDirectory must not surface stale error.
        var failingRead = browser.PreviewAsync("slow-fail.cs");
        browser.BackToList();
        Expect(slowErrorCancelled && browser.Preview is null && !browser.Busy, "BackToList did not cancel pending read.");
        slowErrorGate.SetException(new InvalidDataException("stale failure"));
        await failingRead;
        Expect(browser.Error is null && browser.Preview is null && !browser.Busy,
            "Stale preview error surfaced after returning to list.");

        // Breadcrumbs and leaf display names preserve full relative paths.
        await browser.BrowseDirectoryAsync("src/deep");
        Expect(browser.Breadcrumbs("demo").SequenceEqual([("demo", "."), ("src", "src"), ("deep", "src/deep")]) &&
            Formlight.Agent.Web.Components.Composition.SourceBrowserState.LeafName("src/deep/Entry.cs") == "Entry.cs" &&
            browser.DirectFiles().SequenceEqual(["src/deep/leaf.cs"]),
            "Breadcrumbs or direct file extraction mismatch.");

        // 2. Single-level listing keeps src/ visible alongside 205 artifacts, while showing truncation on dense folders.
        using var files = new WorkspaceFixture();
        var root = files.First;
        Directory.CreateDirectory(Path.Combine(root, "artifacts"));
        Directory.CreateDirectory(Path.Combine(root, "src", "module"));
        Directory.CreateDirectory(Path.Combine(root, ".hidden"));
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        for (var i = 0; i < 205; i++)
        {
            File.WriteAllText(Path.Combine(root, "artifacts", $"{i:D3}.txt"), "data");
            File.WriteAllText(Path.Combine(root, $"root-artifact-{i:D3}.txt"), "data");
        }
        File.WriteAllText(Path.Combine(root, "src", "module", "Entry.cs"), "class Entry {}\n");
        var options = await ConfigureLocalAsync(files, token);
        var checkout = options.Workspaces.Find("local")!;
        using var real = new Formlight.Agent.Web.Components.Composition.SourceBrowserState(
            picking: false,
            browse: (dir, ct) => WorkspaceFiles.BrowseAsync(checkout, dir, ct),
            discover: (name, ct) => WorkspaceFiles.DiscoverAsync(checkout, name, ct),
            read: (path, ct) => WorkspaceFiles.ReadAsync(checkout, SourceReference.Parse(path), ct, showContext: true));
        await real.BrowseDirectoryAsync(".");
        var rootFolders = real.Folders().ToArray();
        Expect(real.ShowTruncationNotice &&
            rootFolders.SequenceEqual(["artifacts", "src"]) &&
            !rootFolders.Contains(".hidden", StringComparer.Ordinal) &&
            !rootFolders.Contains("bin", StringComparer.Ordinal),
            "Root single-level listing missed src alongside 205 files or leaked excluded folders.");
        await real.BrowseDirectoryAsync("artifacts");
        Expect(real.ShowTruncationNotice && real.DirectFiles().Count() == 200,
            "Dense directory did not surface truncation notice.");
        await real.BrowseDirectoryAsync("src");
        Expect(!real.ShowTruncationNotice && real.Folders().SequenceEqual(["src/module"]),
            "Drilling into src failed.");
        await real.BrowseDirectoryAsync("src/module");
        Expect(!real.ShowTruncationNotice && real.DirectFiles().SequenceEqual(["src/module/Entry.cs"]),
            "Drilling into src/module failed.");
        await real.SearchAsync("Entry.cs", 0);
        Expect(real.Matches().Contains("src/module/Entry.cs", StringComparer.Ordinal),
            "Named search failed to find Entry.cs.");

        // 3. ToolGroup wave timing accounts for MaxParallelReads=4 waves instead of collapsing 8 calls to max(100ms).
        static ToolDisplay MakeRead(string id, long ms)
        {
            return new(new(new(id, "read_file", """{"path":"a.cs"}"""), new(ToolStatus.Completed, "ok")) { DurationMs = ms }, id, false, 0);
        }
        var eightReads = Enumerable.Range(0, 8).Select(i => MakeRead($"r{i}", 100)).ToArray();
        var waveGroup = ToolGroup.Collect(eightReads).Single();
        Expect(waveGroup.ParallelReadWave && waveGroup.DurationMs == 200,
            $"Expected 2 waves of 4x100ms = 200ms, got {waveGroup.DurationMs}.");
        var threeReads = new[] { MakeRead("a", 40), MakeRead("b", 120), MakeRead("c", 80) };
        Expect(ToolGroup.Collect(threeReads).Single().DurationMs == 120, "Single parallel wave should report max duration.");

        // 4. DiffText.Parse keeps +++ / --- lines inside hunks as added/removed with continuous line numbers,
        //    while classifying file headers outside hunks as meta.
        const string cppAndMarkdownDiff = """
            --- a/counter.cpp
            +++ b/counter.cpp
            @@ -1,2 +1,3 @@
             int counter = 0;
            ----
            +++counter;
            +return counter;
            --- a/next.md
            +++ b/next.md
            @@ -1 +1 @@
            -old
            +new
            """;
        var parsed = DiffText.Parse(cppAndMarkdownDiff);
        Expect(parsed[0] is { Kind: "meta", Gutter: "" } && parsed[1] is { Kind: "meta", Gutter: "" },
            "File headers before hunk should be meta.");
        Expect(parsed[4] is { Kind: "removed", Gutter: "  2    ", Text: "----" },
            $"Deleted Markdown rule inside hunk misparsed: {parsed[4]}");
        Expect(parsed[5] is { Kind: "added", Gutter: "      2", Text: "+++counter;" },
            $"Added ++counter inside hunk misparsed: {parsed[5]}");
        Expect(parsed[6] is { Kind: "added", Gutter: "      3", Text: "+return counter;" },
            $"Line number after +++counter broke: {parsed[6]}");
        Expect(parsed[7] is { Kind: "meta", Gutter: "" } && parsed[8] is { Kind: "meta", Gutter: "" },
            $"Second file headers after hunk finished were not meta: {parsed[7]}, {parsed[8]}");
        Expect(parsed[10] is { Kind: "removed", Gutter: "  1    " } && parsed[11] is { Kind: "added", Gutter: "      1" },
            $"Omitted hunk count (@@ -1 +1 @@) misparsed: {parsed[10]}, {parsed[11]}");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted an invalid recovery request.");
    }
}
