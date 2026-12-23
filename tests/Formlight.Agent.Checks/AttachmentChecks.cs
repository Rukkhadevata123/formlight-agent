using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Web.Hosting;
using static Formlight.Agent.Checks.DeskFixture;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class AttachmentChecks
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private const string FileName = "sub/说明 文档.txt";

    internal static async Task SourceBoundaries()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        File.WriteAllText(Path.Combine(files.First, FileName), "alpha\r\n中文🌲\r\nomega\n");
        File.WriteAllText(Path.Combine(files.Second, FileName), "alpha\r\n中文🌲\r\nomega\n");
        File.WriteAllText(Path.Combine(files.First, "说明 文档.txt"), "wrong file");
        var options = await ConfigureAsync(Path.Combine(files.Home, "settings.json"), default,
            "--root", files.First, "--workspace", "other", files.Second);
        var checkout = options.Workspaces.Find("local")!;
        var paths = WorkspaceFiles.Discover(checkout, options.Providers.ProtectedPaths(), default).Paths;
        Expect(paths.Count(p => p.EndsWith("说明 文档.txt", StringComparison.Ordinal)) == 2 &&
            paths.All(p => !p.StartsWith('.')), "File search collapsed paths or exposed private metadata.");
        var selected = SourceReference.Parse(FileName + "#L2-L3");
        Expect(selected == SourceReference.Parse(FileName + ":2-3"), "Location syntax disagrees.");
        var preview = await WorkspaceFiles.ReadAsync(checkout, selected, default);
        Expect(preview.Text == "中文🌲\nomega\n", "Wrong file or CRLF mapping.");
        var snippet = preview.Select(1, 4);
        Expect(snippet.Label == FileName + ":2 · 片段 3 字符", "Wrong selection label.");
        Reject(() => preview.Select(0, 3));
        Reject(() => preview.Select(3, 5));
        foreach (var path in new[] { "../x", "a/../b", "/etc/hosts", @"C:\a", "a:0", "a:3-2", "a:1-99999999999" })
            Reject(() => SourceReference.Parse(path));
        foreach (var path in new[] { ".env", ".git/HEAD", "guide.txt:4", "guide.txt:2-4", "missing.txt" })
            await RejectAsync(() => WorkspaceFiles.ReadAsync(checkout, SourceReference.Parse(path), default));
        var truncated = await WorkspaceFiles.ReadAsync(checkout, new("large.txt"), default);
        Reject(() => truncated.Select());
        var service = new ResponseFixture();
        await using var desk = Open(options, service);
        var choice = options.Providers.Choices().Single();
        var submit = new Submission("check", "local", choice, false, null, null, false, Inputs: new() { Files = [snippet] });
        await RejectAsync(() => desk.StartAsync(submit with { Project = "other" }));
        File.Move(Path.Combine(files.First, FileName), Path.Combine(files.First, "old.txt"));
        File.WriteAllText(Path.Combine(files.First, FileName), "alpha\r\n替换🌲\r\nomega\n");
        await RejectAsync(() => desk.StartAsync(submit));
        Expect(service.Requests.Count == 0 && desk.Threads().Length == 0, "A stale selection started a request.");
    }

    internal static async Task AttachmentAdmission()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var options = await ConfigureAsync(Path.Combine(files.Home, "settings.json"), default, "--root", files.First);
        var registry = options.Providers;
        var image = new PngInput(Convert.FromBase64String(Png));
        Reject(() => new PngInput(new byte[PngInput.MaxBytes + 1]));
        Reject(() => new PngInput("bad"u8));
        var large = Convert.FromBase64String(Png);
        large[18] = 17;
        Reject(() => new PngInput(large));
        var service = new ResponseFixture();
        await using var desk = Open(options, service);
        var inputs = new TurnInputs { Images = [image] };
        Submission Submit()
        {
            return new("check", "local", registry.Choices().Single(), false, null, null, false, Inputs: inputs);
        }
        await RejectAsync(() => desk.StartAsync(Submit()));
        registry.ConfigureModel(Submit().Provider, "test", "", null, settings: new(new(InputModalities: "text")));
        await RejectAsync(() => desk.StartAsync(Submit()));
        registry.ConfigureModel(Submit().Provider, "test", "", null, settings: new(new(InputModalities: "text,image")));
        await RejectAsync(() => desk.StartAsync(Submit() with { Prompt = "/compact" }));
        await RejectAsync(() => desk.StartAsync(Submit() with { Inputs = new() { Images = [image, image, image, image] } }));
        Expect(service.Requests.Count == 0 && desk.Threads().Length == 0, "Failed attachments submitted a partial prompt.");
    }

    internal static async Task AttachmentRequests()
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(default);
        var path = Path.Combine(files.Home, "settings.json");
        File.WriteAllText(Path.Combine(files.First, FileName), "unselected-top\r\nxxSELECTED-ONLYyy\r\nunselected-bottom");
        var options = await ConfigureAsync(path, default, "--root", files.First);
        var root = options.Workspaces.Find("local")!;
        var registry = options.Providers;
        registry.ConfigureModel(registry.Choices().Single(), "test", "", null, settings: new(new(InputModalities: "text,image")));
        registry.SetLimits(registry.Choices().Single(), 16000, 1024, new(), 3, null);
        var preview = await WorkspaceFiles.ReadAsync(root, new(FileName), default);
        var start = preview.Text.IndexOf("SELECTED", StringComparison.Ordinal);
        var inputs = new TurnInputs
        {
            Files = [preview.Select(start, start + "SELECTED-ONLY".Length)],
            Images = [new(Convert.FromBase64String(Png))]
        };
        var service = new ResponseFixture(ToolStream("a", "read_file", """{"path":"guide.txt"}"""),
            ToolStream("b", "read_file", """{"path":"notes.txt"}"""), Answer("Done."), Answer("Next."));
        await using var desk = Open(options, service);
        var choice = registry.Choices().Single();
        var id = await desk.StartAsync(new("inspect", "local", choice, false, null, null, false, Record: true, Inputs: inputs));
        await FinishedAsync(desk, id, default);
        var turn = desk.Read(id, 1).Single();
        Expect(turn.Result.Status == TurnStatus.Completed && service.Requests.Count == 3 && turn.AttachmentLabels.Length == 2,
            $"Attachment request failed: {turn.Result.Error}");
        foreach (var request in service.Requests)
        {
            var parts = request.GetProperty("input").EnumerateArray()
                .Where(i => i.TryGetProperty("role", out var r) && r.ValueEquals("user"))
                .SelectMany(i => i.GetProperty("content").EnumerateArray()).ToArray();
            var image = parts.Single(i => i.GetProperty("type").ValueEquals("input_image"));
            var text = parts.Single(i => i.TryGetProperty("text", out var t) &&
                t.GetString()!.Contains("SELECTED-ONLY", StringComparison.Ordinal)).GetProperty("text").GetString()!;
            Expect(image.GetProperty("image_url").ValueEquals("data:image/png;base64," + Png) &&
                text.Contains(FileName + ":2", StringComparison.Ordinal) && text.EndsWith("\nSELECTED-ONLY", StringComparison.Ordinal),
                "Wrong image or source selection on the wire.");
        }
        var saved = JsonSerializer.Serialize(turn);
        Expect(!saved.Contains("SELECTED-ONLY", StringComparison.Ordinal) && !saved.Contains(Png, StringComparison.Ordinal) &&
            turn.Result.Recording is not null && turn.Result.Diagnostics!.Requests.All(r =>
                r.Input!.Parts.Single(p => p.Source == InputSource.Image).Tokens is 130 or 131),
            "Attachment was recorded or budgeted as text.");
        await desk.StartAsync(new("again", "local", choice, false, id, turn.TurnId, false));
        await FinishedAsync(desk, id, default);
        var next = service.Requests[3].GetRawText();
        Expect(!next.Contains("SELECTED-ONLY", StringComparison.Ordinal) && !next.Contains(Png, StringComparison.Ordinal),
            "Attachments leaked into the next turn.");

        var cli = new ResponseFixture(Answer("ok"));
        using var http = new HttpClient(cli);
        var png = Path.Combine(files.Home, "sample.png");
        File.WriteAllBytes(png, Convert.FromBase64String(Png));
        using var trace = new StringWriter();
        var code = await new AskCommand(http).RunAsync(["ask", "--root", files.First, "--settings", path,
            "--file", FileName + ":2", "--file", "guide.txt:1", "--image", png, "check"], TextWriter.Null, trace, default);
        var wire = cli.Requests.Single().GetRawText();
        Expect(code == 0 && wire.Contains("input_image", StringComparison.Ordinal) && wire.Contains("xxSELECTED-ONLYyy", StringComparison.Ordinal)
            && !wire.Contains("unselected", StringComparison.Ordinal) && trace.ToString().Contains("guide.txt:1", StringComparison.Ordinal),
            "CLI selection did not match the requested lines.");
    }

    internal static async Task AttachmentCompaction()
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        File.WriteAllText(Path.Combine(files.First, "note.txt"), "CURRENT-SOURCE");
        var options = await ConfigureAsync(Path.Combine(files.Home, "settings.json"), default, "--root", files.First);
        var registry = options.Providers;
        registry.ConfigureModel(registry.Choices().Single(), "test", "", null, settings: new(new(InputModalities: "text,image")));
        registry.SetLimits(registry.Choices().Single(), 4096, 1024, new(), 4, null);
        registry.SetHarness(registry.Harness(), user: new(CompactAtPercent: 20));
        var choice = registry.Choices().Single();
        var service = new ResponseFixture(Answer(string.Concat(Enumerable.Repeat(" alpha", 1400))),
            Answer("Older history."), Answer("Done."));
        await using var desk = Open(options, service);
        var id = await desk.StartAsync(new("seed", "local", choice, false, null, null, false));
        await FinishedAsync(desk, id, default);
        var last = desk.Read(id, 1).Single();
        var inputs = new TurnInputs { References = [new("note.txt")], Images = [new(Convert.FromBase64String(Png))] };
        await desk.StartAsync(new("inspect", "local", choice, false, id, last.TurnId, false, Inputs: inputs));
        await FinishedAsync(desk, id, default);
        Expect(desk.Read(id, 1).Single().Result is { Status: TurnStatus.Completed, Steps: [{ Compaction: not null }, _] },
            "Missing compacted turn.");
        var checkpoint = service.Requests[1].GetRawText();
        var resumed = service.Requests[2].GetRawText();
        Expect(!checkpoint.Contains("CURRENT-SOURCE", StringComparison.Ordinal) && !checkpoint.Contains(Png, StringComparison.Ordinal) &&
            resumed.Split("CURRENT-SOURCE").Length == 2 && resumed.Split(Png).Length == 2,
            "Compaction consumed, duplicated or lost this turn's selections.");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted an invalid attachment.");
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Accepted an invalid reference.");
    }
}
