using System.Diagnostics;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Web.Hosting;
using Formlight.Agent.Web.Hosting.Jobs;
using Microsoft.Extensions.Logging.Abstractions;
using static Formlight.Agent.Checks.ReplayFixture;
using static Formlight.Agent.Checks.ResponseFixture;

namespace Formlight.Agent.Checks;

internal static class JobChecks
{
    internal const string Artifact = "bin/Debug/net11.0/Probe.dll";
    private const string Build = "dotnet build Probe.csproj --disable-build-servers --nologo -v:minimal";

    internal static void Project(string root)
    {
        Directory.CreateDirectory(root);
        var probe = System.Security.SecurityElement.Escape(typeof(JobChecks).Assembly.Location);
        File.WriteAllText(Path.Combine(root, "Probe.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <RestoreSources>$(MSBuildProjectDirectory)</RestoreSources>
                <NuGetAudit>false</NuGetAudit>
              </PropertyGroup>
              <Target Name="Gate" BeforeTargets="CoreCompile">
                <Exec Command="dotnet &quot;{probe}&quot; --build-gate" StandardOutputImportance="High"/>
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "Probe.cs"), "public class Probe { }");
    }

    internal static async Task GateAsync()
    {
        File.AppendAllText("starts", "x");
        Console.WriteLine("BUILD_GATE");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        while (!File.Exists("continue"))
            await Task.Delay(100, deadline.Token);
        Console.WriteLine("BUILD_RELEASED");
    }

    internal static string StartJob(string command = Build, string? artifact = Artifact)
    {
        var call = Function("build", "start_job", JsonSerializer.Serialize(new { command, artifact }));
        return Start(0, "build", "start_job") + Finish(0, call) + Completed(call);
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition())
            await Task.Delay(50, token);
    }

    internal static async Task<JobRecord> SubmittedAsync(AgentDesk desk, string project, CancellationToken token)
    {
        var id = await desk.StartAsync(new("Build", project, desk.Providers.Choices().Single().Label,
            true, null, null, false));
        await WaitAsync(() => desk.Current(id) is null, token);
        var turn = desk.Read(id, 1).Single();
        Expect(turn.Result.Status == TurnStatus.Completed, $"Turn did not finish: {turn.Result.Error}");
        var exchange = turn.Result.Steps.First().Exchanges.Single();
        var job = desk.Jobs.Read(id, exchange.Call.OperationId!.Value)!;
        Expect(job.ToolCallId == exchange.Call.Id && job.TurnId == turn.TurnId && job.Target == turn.Target &&
            job.JobId == JsonElement.Parse(exchange.Result.Content).GetProperty("data").GetProperty("jobId").GetGuid(),
            "Admission was not correlated with the model request.");
        return job;
    }

    internal static async Task BuildAsync(bool longBuild, CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        Project(files.First);
        Project(files.Second);
        File.WriteAllText(Path.Combine(files.Second, "continue"), "");
        var options = await WebOptions.LoadAsync(["--settings", Path.Combine(files.Home, "settings.json"),
            "--workspace", "first", files.First, "--workspace", "second", files.Second], token);
        options.Providers.Save("fixture", "https://provider.invalid/api", "test", "dummy-fixture", false, true);
        var query = Function("status", "job_status", "{}");
        var responses = new ResponseFixture(StartJob(), Answer("accepted"),
            StartJob("touch should-not-run", null), Answer("waiting"),
            StartJob(), Answer("second"), Start(0, "status", "job_status") + Finish(0, query) + Completed(query), Answer("done"));
        var log = NullLogger<AgentDesk>.Instance;
        JobRecord first;
        await using (var desk = new AgentDesk(options, responses, new DeskChecks.Lifetime(), log))
        {
            first = await SubmittedAsync(desk, "first", token);
            JobRecord Read(JobRecord job)
            {
                return desk.Jobs.Read(job.ConversationId, job.OperationId)!;
            }
            await WaitAsync(() => Read(first).Stdout.Since(0).Text.Contains("BUILD_GATE", StringComparison.Ordinal), token);
            var timer = Stopwatch.StartNew();
            var live = Read(first);
            Expect(live is { Active: true, RunId: not null, CallId: not null, SessionNumber: > 0 }, "Missing live call.");
            Console.WriteLine($"RUN {first.JobId} blocked in CoreCompile after turn {first.TurnId}");
            DeskChecks.RejectDelete(() => desk.Delete(desk.Threads().Single()));
            var queued = await SubmittedAsync(desk, "first", token);
            await WaitAsync(() => Read(queued).Phase == "Queued", token);
            Expect(!desk.Jobs.Cancel(first.ConversationId, queued.OperationId, queued.JobId) &&
                !desk.Jobs.Cancel(queued.ConversationId, queued.OperationId, first.JobId) &&
                desk.Jobs.Cancel(queued.ConversationId, queued.OperationId, queued.JobId), "Cross-job cancel.");
            await WaitAsync(() => !Read(queued).Active, token);
            Expect(Read(queued) is { Outcome: "Cancelled", Cleanup: "NotStarted" }, "Queued job ran.");
            var other = await SubmittedAsync(desk, "second", token);
            await WaitAsync(() => !Read(other).Active, token);
            Expect(Read(other) is { ExitCode: 0, ArtifactBytes: > 0 } && Read(first).Active, "Other build blocked.");
            if (longBuild)
                await Task.Delay(TimeSpan.FromSeconds(185), token);
            File.WriteAllText(Path.Combine(files.First, "continue"), "");
            await WaitAsync(() => !Read(first).Active, token);
            var complete = Read(first);
            var (Text, Gap) = complete.Stdout.Since(live.Stdout.Cursor);
            Expect(complete is { Outcome: "Completed", ExitCode: 0, Cleanup: "Complete", ArtifactBytes: > 0 } &&
                complete.CallId == live.CallId && !Gap && Text.Contains("BUILD_RELEASED", StringComparison.Ordinal)
                && !Text.Contains("BUILD_GATE", StringComparison.Ordinal), "Lost incremental build result.");
            Expect(!desk.Jobs.Cancel(first.ConversationId, first.OperationId, first.JobId) &&
                !File.Exists(Path.Combine(files.First, "should-not-run")), "Stale cancellation or unexpected write.");
            Console.WriteLine($"PASS isolated builds and queued cancellation, elapsed {timer.Elapsed}, {complete.ArtifactBytes} bytes");
            var follow = await desk.StartAsync(new("Check status", "first", desk.Providers.Choices().Single().Label,
                false, first.ConversationId, first.TurnId, false));
            await WaitAsync(() => desk.Current(follow) is null, token);
            Expect(responses.Requests.Count == 8 && responses.Requests.Last().GetRawText().Contains("BUILD_RELEASED",
                StringComparison.Ordinal), "Next turn did not receive the job result.");
        }

        await using var restarted = new AgentDesk(options, new ResponseFixture(), new DeskChecks.Lifetime(), log);
        var recovered = restarted.Jobs.Read(first.ConversationId, first.OperationId)!;
        var dll = Path.Combine(files.First, Artifact);
        var expected = File.ReadAllBytes(dll);
        File.WriteAllText(dll, "newer build");
        using (var archive = restarted.Jobs.Download(first.ConversationId, first.OperationId, "artifact.bin", out var name)!)
        {
            using var actual = new MemoryStream();
            archive.CopyTo(actual);
            Expect(recovered.JobId == first.JobId && recovered.ExitCode == 0 && name == "Probe.dll" && expected.SequenceEqual(actual.ToArray()) &&
                File.ReadAllText(Path.Combine(files.First, "starts")) == "x", "Replayed or stale artifact.");
        }
        restarted.Delete(restarted.Threads().Single(t => t.Id == first.ConversationId));
        Expect(restarted.Jobs.Read(first.ConversationId, first.OperationId) is null &&
            File.ReadAllText(dll) == "newer build", "Conversation deletion affected workspace files.");
        Console.WriteLine("PASS follow-up, host restart, original DLL snapshot, one start and safe deletion");
    }
}
