using System.Diagnostics;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Web.Hosting;
using Formlight.Agent.Web.Hosting.Jobs;
using static Formlight.Agent.Checks.Fixtures.ResponseFixture;

namespace Formlight.Agent.Checks.Integration;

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
        return ToolStream("build", "start_job", JsonSerializer.Serialize(new { command, artifact }));
    }

    internal static async Task<JobRecord> SubmittedAsync(AgentDesk desk, string project, CancellationToken token)
    {
        var id = await desk.StartAsync(new("Build", project, desk.Providers.Choices().Single(),
            true, null, null, false));
        await DeskFixture.FinishedAsync(desk, id, token);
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
        var options = await DeskFixture.ConfigureAsync(files.Settings, token,
            "--workspace", "first", files.First, "--workspace", "second", files.Second);
        var pendingAside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var responses = new ResponseFixture(StartJob(), Answer("accepted"), Answer("aside"), Answer("cancelled"),
            StartJob("touch should-not-run", null), Answer("waiting"),
            StartJob(), Answer("second"), ToolStream("status", "job_status", "{}"), Answer("done"))
        {
            BeforeResponse = (index, cancellation) =>
            {
                if (index != 3)
                    return Task.CompletedTask;
                pendingAside.SetResult();
                return Task.Delay(Timeout.Infinite, cancellation);
            }
        };
        JobRecord first;
        await using (var desk = DeskFixture.Open(options, responses, token))
        {
            first = await SubmittedAsync(desk, "first", token);
            JobRecord Read(JobRecord job)
            {
                return desk.Jobs.Read(job.ConversationId, job.OperationId)!;
            }
            await DeskFixture.WaitAsync(desk, () => Read(first).Stdout.Since(0).Text.Contains("BUILD_GATE", StringComparison.Ordinal), token);
            var timer = Stopwatch.StartNew();
            var live = Read(first);
            Expect(options.Workspaces.Find("first")!.Slot!.InUse && !options.Workspaces.Find("second")!.Slot!.InUse,
                "A background job must hold only its own workspace.");
            Expect(live is { Active: true, RunId: not null, CallId: not null, SessionNumber: > 0 }, "Missing live call.");
            Console.WriteLine($"RUN {first.JobId} blocked in CoreCompile after turn {first.TurnId}");
            Reject(() => desk.Delete(desk.Threads().Single()));
            var model = desk.Providers.Choices().Single();
            var source = desk.Read(first.ConversationId, 1).Single();
            var branch = desk.Fork(source.Location);
            Expect(!desk.Jobs.HasActive(branch) && desk.Jobs.Read(branch, first.OperationId) is null, "Fork copied a job.");
            var aside = await desk.AskAsideAsync(first.ConversationId, first.TurnId, model, "explain", null, token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var interrupted = desk.AskAsideAsync(first.ConversationId, first.TurnId, model, "stop", null, cancel.Token);
            await pendingAside.Task.WaitAsync(token);
            await cancel.CancelAsync();
            Expect(aside.Status == TurnStatus.Completed && (await interrupted).Status == TurnStatus.Cancelled &&
                Read(first).Active && desk.Read(first.ConversationId, 2) is [var original] && original.TurnId == first.TurnId,
                "Side requests affected the compiler or main history.");
            Console.WriteLine("PASS independent answer, cancellation and text-only fork during CoreCompile");
            var queued = await SubmittedAsync(desk, "first", token);
            await DeskFixture.WaitAsync(desk, () => Read(queued).Phase == "Queued", token);
            Expect(!desk.Jobs.Cancel(first.ConversationId, queued.OperationId, queued.JobId) &&
                !desk.Jobs.Cancel(queued.ConversationId, queued.OperationId, first.JobId) &&
                desk.Jobs.Cancel(queued.ConversationId, queued.OperationId, queued.JobId), "Cross-job cancel.");
            await DeskFixture.WaitAsync(desk, () => !Read(queued).Active, token);
            Expect(Read(queued) is { Outcome: "Cancelled", Cleanup: "NotStarted" }, "Queued job ran.");
            var other = await SubmittedAsync(desk, "second", token);
            await DeskFixture.WaitAsync(desk, () => !Read(other).Active, token);
            Expect(Read(other) is { ExitCode: 0, ArtifactBytes: > 0 } && Read(first).Active, "Other build blocked.");
            if (longBuild)
                await Task.Delay(TimeSpan.FromSeconds(185), token);
            File.WriteAllText(Path.Combine(files.First, "continue"), "");
            await DeskFixture.WaitAsync(desk, () => !Read(first).Active, token);
            var complete = Read(first);
            var (Text, Gap) = complete.Stdout.Since(live.Stdout.Cursor);
            Expect(complete is { Outcome: "Completed", ExitCode: 0, Cleanup: "Complete", ArtifactBytes: > 0 } &&
                complete.CallId == live.CallId && !Gap && Text.Contains("BUILD_RELEASED", StringComparison.Ordinal)
                && !Text.Contains("BUILD_GATE", StringComparison.Ordinal), "Lost incremental build result.");
            Expect(!desk.Jobs.Cancel(first.ConversationId, first.OperationId, first.JobId) &&
                !File.Exists(Path.Combine(files.First, "should-not-run")), "Stale cancellation or unexpected write.");
            Console.WriteLine($"PASS isolated builds and queued cancellation, elapsed {timer.Elapsed}, {complete.ArtifactBytes} bytes");
            Expect(!options.Workspaces.Find("first")!.Slot!.InUse, "Writer survived the last job.");
            var follow = await desk.StartAsync(new("Check status", "first", desk.Providers.Choices().Single(),
                false, first.ConversationId, first.TurnId, false));
            await DeskFixture.FinishedAsync(desk, follow, token);
            Expect(responses.Requests.Count == 10 && responses.Requests.Last().GetRawText().Contains("BUILD_RELEASED",
                StringComparison.Ordinal), "Next turn did not receive the job result.");
        }

        await using var restarted = DeskFixture.Open(options, new ResponseFixture(), token);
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

    internal static async Task EnvironmentAsync(CancellationToken token)
    {
        const string probe = "FORMLIGHT_ENV_FILTER_PROBE";
        string[] windowsKeys = ["SystemDrive", "ProgramData", "ALLUSERSPROFILE"];
        var saved = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var files = new WorkspaceFixture();
        Directory.CreateDirectory(files.First);
        var options = await DeskFixture.ConfigureAsync(files.Settings, token, "--workspace", "env", files.First);
        var responses = new ResponseFixture(StartJob(@"env -0 | tr '\n\0' ' \n'", null), Answer("accepted"));
        try
        {
            saved[probe] = Environment.GetEnvironmentVariable(probe);
            Environment.SetEnvironmentVariable(probe, "should-not-leak");
            foreach (var key in windowsKeys)
            {
                var current = Environment.GetEnvironmentVariable(key);
                saved[key] = current;
                if (string.IsNullOrEmpty(current))
                {
                    current = key == "SystemDrive" ? "C:" : @"C:\ProgramData";
                    Environment.SetEnvironmentVariable(key, current);
                }
                expected[key] = current;
            }

            await using var desk = DeskFixture.Open(options, responses, token);
            var job = await SubmittedAsync(desk, "env", token);
            await DeskFixture.WaitAsync(desk, () => !desk.Jobs.Read(job.ConversationId, job.OperationId)!.Active, token);
            var complete = desk.Jobs.Read(job.ConversationId, job.OperationId)!;
            var (stdout, gap) = complete.Stdout.Since(0);
            Expect(complete is { Outcome: "Completed", ExitCode: 0, Cleanup: "Complete" } && !gap,
                $"Background job environment probe failed: {complete}");
            ExpectShellEnvironment(stdout, files.First, probe, expected);
            Console.WriteLine("PASS background job preserves Windows system directories and filters probe");
        }
        finally
        {
            foreach (var (key, value) in saved)
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    internal static void ExpectShellEnvironment(string stdout, string root, string probe,
        IReadOnlyDictionary<string, string> expectedWindows)
    {
        var observed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var split = line.IndexOf('=');
            if (split > 0)
                observed[line[..split]] = line[(split + 1)..];
        }
        Expect(!observed.ContainsKey(probe), "Unlisted environment probe leaked into Bash.");
        Expect(observed.ContainsKey("PATH"), "Existing allowlisted PATH variable was missing.");
        Expect(!Directory.Exists(Path.Combine(root, "%SystemDrive%")), "Literal %SystemDrive% directory appeared in workspace.");
        foreach (var (key, value) in expectedWindows)
        {
            if (OperatingSystem.IsWindows())
            {
                Expect(observed.TryGetValue(key, out var actual) && string.Equals(actual, value, StringComparison.Ordinal),
                    $"Windows Bash missed or altered {key}: expected '{value}', actual '{actual ?? "<missing>"}'.");
            }
            else
            {
                Expect(!observed.ContainsKey(key), $"Windows-only variable {key} leaked on non-Windows.");
            }
        }
    }
}
