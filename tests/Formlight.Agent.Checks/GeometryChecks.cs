using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;
using Formlight.Agent.Web.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

// The geometry contract belongs to this experiment. Production tools handle ordinary commands and text files.
internal static class GeometryChecks
{
    private const string FileName = "nurbs-grid.json";
    private const string Question = "请检查 nurbs-grid.json 中的位置误差、法向夹角和折痕。";
    private sealed record Peak(double Value, double U, double V);
    private sealed record Position(string Unit, Peak Max, double Rms, double Tolerance);
    private sealed record Normal(string Unit, Peak Max, double Tolerance, int Compared, int Unavailable, int Mismatches);
    private sealed record Report(int Schema, string Surface, string Device, string Vulkan, uint Driver,
        string Occt, string Slang, int USegments, int VSegments, int Samples, Position Position, Normal Normal, bool Passed);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static void CopyReport(string root)
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", FileName), Path.Combine(root, FileName));
    }

    private static void CopyProbe(string build, string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "shaders"));
        foreach (var item in Directory.EnumerateFiles(build, "*.dll"))
            File.Copy(item, Path.Combine(root, Path.GetFileName(item)));
        foreach (var name in new[] { "nurbs_grid_check.exe", "shaders/nurbs_grid.comp.spv" })
            File.Copy(Path.Combine(build, name), Path.Combine(root, name));
    }

    private static string Summary(Report report)
    {
        var p = report.Position;
        var n = report.Normal;
        return FormattableString.Invariant($"""
            **OCCT 与 Slang 对照 · {(report.Passed ? "通过" : "未通过")}**

            {report.Device} · {report.Samples} 个采样点

            | 指标 | 最大值 | 参数 (u, v) | 容差 |
            | --- | --- | --- | --- |
            | 位置 | {p.Max.Value:G6} mm | ({p.Max.U}, {p.Max.V}) | {p.Tolerance} mm |
            | 有向法向夹角 | {n.Max.Value:G6}° | ({n.Max.U}, {n.Max.V}) | {n.Tolerance}° |

            位置 RMS 为 {p.Rms:G6} mm。比较了 {n.Compared} 组法向，折痕上有 {n.Unavailable} 个点双方均无法向，可用性不一致 {n.Mismatches} 个。
            """);
    }

    // Compose a simulated response exclusively from the tool evidence that reached the wire.
    internal static string Reply(JsonElement input, bool dispatch = false)
    {
        var outputs = input.EnumerateArray().Where(item => item.TryGetProperty("output", out _)).ToArray();
        if (outputs.Length == 0)
        {
            var read = Function("report", "read_file", """{"path":"nurbs-grid.json"}""");
            if (!dispatch)
                return Start(0, "report") + Finish(0, read) + Completed(read);
            var run = Function("gpu", "bash", """{"command":"./nurbs_grid_check.exe > nurbs-grid.json"}""");
            return Start(0, "gpu", "bash") + Finish(0, run) + Start(1, "report") + Finish(1, read) + Completed(run, read);
        }

        JsonElement Evidence(string id)
        {
            var item = outputs.Single(output => output.GetProperty("call_id").GetString() == id);
            var envelope = JsonElement.Parse(item.GetProperty("output").GetString()!);
            Expect(envelope.GetProperty("outcome").GetString() == "Completed", $"Failed {id}: {envelope}");
            return envelope.GetProperty("data");
        }
        if (dispatch)
        {
            var process = Evidence("gpu");
            Expect(process.GetProperty("exitCode").GetInt32() == 0 && !process.GetProperty("timedOut").GetBoolean(),
                $"Hardware check did not pass: {process}");
        }
        var file = Evidence("report");
        Expect(!file.GetProperty("truncated").GetBoolean(), "Partial geometry evidence.");
        var report = JsonSerializer.Deserialize<Report>(file.GetProperty("content").GetString()!, Json)!;
        return Answer(Summary(report));
    }

    private static void Verify(Report report)
    {
        static bool OnGrid(Peak point)
        {
            // Knot domains [2,5] and [-2,2] sampled in 24 and 16 equal intervals.
            return point.U is >= 2 and <= 5 && point.V is >= -2 and <= 2 &&
                double.IsInteger(point.U * 8) && double.IsInteger(point.V * 4);
        }

        var p = report.Position;
        var n = report.Normal;
        Expect(report is { Schema: 1, Surface: "analytic-rational-v1", USegments: 24, VSegments: 16, Samples: 425 } &&
            !string.IsNullOrWhiteSpace(report.Device) && Version.Parse(report.Vulkan) >= new Version(1, 3) &&
            Version.TryParse(report.Occt, out _) && Version.TryParse(report.Slang, out _), "Wrong surface or device metadata.");
        Expect(p is { Unit: "mm", Tolerance: 1e-4 } && p.Rms >= 0 && p.Rms <= p.Max.Value && OnGrid(p.Max) &&
            n is { Unit: "deg", Tolerance: 1e-3, Compared: 400, Unavailable: 25, Mismatches: 0 } &&
            n.Max.Value >= 0 && OnGrid(n.Max) && n.Max.V != 0.5, "Wrong units, extrema or crease count.");
        Expect(report.Passed && p.Max.Value <= p.Tolerance && n.Max.Value <= n.Tolerance, "Out-of-tolerance report.");
    }

    internal static async Task RunAsync(string? build, CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        if (build is null)
            CopyReport(files.First);
        else
            CopyProbe(build, files.First);

        var settings = Path.Combine(files.Home, "settings.json");
        var options = await WebOptions.LoadAsync(["--settings", settings, "--root", files.First], token);
        options.Providers.Save("fixture", "https://provider.invalid/api", "test", "dummy-fixture", false, true);
        var cli = new ResponseFixture { Respond = input => Reply(input, build is not null) };
        using var http = new HttpClient(cli);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        var exit = await new AskCommand(http).RunAsync([build is null ? "ask" : "edit", "--root", files.First,
            "--settings", settings, build is null ? Question : "请先运行曲面检查。" + Question], output, errors, token);
        Expect(exit == 0 && cli.Requests.Count == 2, $"CLI comparison failed: {errors}");
        var original = File.ReadAllText(Path.Combine(files.First, FileName));
        var reference = JsonSerializer.Deserialize<Report>(original, Json)!;
        Verify(reference);

        var web = new ResponseFixture { Respond = input => Reply(input) };
        await using var desk = new AgentDesk(options, web, new DeskChecks.Lifetime(), NullLogger<AgentDesk>.Instance);
        var id = await desk.StartAsync(new(Question, "local", desk.Providers.Choices().Single().Label, false, null, null, false));
        await DeskChecks.FinishedAsync(desk, id, token);
        var records = new ConversationStore(options.Conversations).Latest().ToArray();
        Expect(records.Length == 2 && web.Requests.Count == 2 && output.ToString().TrimEnd() == Summary(reference),
            "Expected two independent turns over the same report.");
        foreach (var record in records)
        {
            var calls = record.Result.Steps.SelectMany(step => step.Exchanges).ToArray();
            var read = calls.Single(call => call.Call.Name == "read_file");
            var content = JsonElement.Parse(read.Result.Content).GetProperty("data").GetProperty("content").GetString();
            Expect(calls.Length == (record.ConversationId == id || build is null ? 1 : 2) &&
                record.Result.Status == TurnStatus.Completed && record.Result.Steps[^1].Text == Summary(reference) &&
                content == original, "CLI or Web lost report fields or repeated the hardware check.");
        }
        Console.WriteLine(output);
        Console.WriteLine(build is null
            ? "PASS CLI and Web replay of recorded OCCT/Slang evidence (no GPU dispatch)"
            : "PASS CLI dispatched Vulkan once and Web verified the same OCCT/Slang report");
    }
}
