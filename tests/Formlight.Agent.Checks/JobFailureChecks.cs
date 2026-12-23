using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Hosting;
using Formlight.Agent.Web.Hosting.Jobs;
using Formlight.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

internal static class JobFailureChecks
{
    private static readonly OutputRedactor Filter = new("private-token");

    internal static async Task CrashAsync(CancellationToken token)
    {
        var root = Directory.CreateDirectory("project").FullName;
        var options = await DeskFixture.ConfigureAsync("settings.json", token, "--root", root);
        const string command = """
            printf x >> starts
            (
                printf '%s' "$BASHPID" > pid
                touch ready
                for ((i=0; i<500; i++)); do [[ ! -f go ]] || break; sleep 0.05; done
            ) &
            wait
            """;
        var model = new ResponseFixture(JobChecks.StartJob(command, null), ResponseFixture.Answer("Submitted."));
        await using var desk = DeskFixture.Open(options, model);
        var job = await JobChecks.SubmittedAsync(desk, "local", token);
        while (!File.Exists(Path.Combine(root, "ready")))
            await Task.Delay(25, token);
        Expect(desk.Jobs.Read(job.ConversationId, job.OperationId)!.Active, "Job ended before crash.");
        Environment.Exit(46);
    }

    internal static async Task RestartAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        var probe = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(JobChecks).Assembly.Location, "--crash-job" },
            WorkingDirectory = files.Home,
            CreateNoWindow = true,
            InheritedHandles = []
        };
        var result = await Process.RunAsync(probe, token);
        var root = Path.Combine(files.Home, "project");
        Expect(result.ExitCode == 46, $"Unexpected crash probe exit {result.ExitCode}.");
        var options = await WebOptions.LoadAsync(["--settings", Path.Combine(files.Home, "settings.json"), "--root", root], token);
        if (OperatingSystem.IsLinux())
        {
            // Linux descendants retain the workspace writer until they exit, even after the host dies.
            var pid = int.Parse(File.ReadAllText(Path.Combine(root, "pid")), CultureInfo.InvariantCulture);
            using var child = Process.GetProcessById(pid);
            try
            {
                await using var premature = await options.Workspaces.Find("local")!.Slot!.AcquireAsync(token);
                throw new InvalidOperationException("Surviving process lost the workspace lease.");
            }
            catch (WorkspaceBusyException) { }
            finally { File.WriteAllText(Path.Combine(root, "go"), ""); }
            await child.WaitForExitAsync(token);
        }
        await using var desk = DeskFixture.Open(options, new ResponseFixture());
        var id = desk.Threads().Single().Id;
        var exchange = desk.Read(id, 1).Single().Result.Steps[0].Exchanges.Single();
        var original = JsonElement.Parse(exchange.Result.Content).GetProperty("data").GetProperty("jobId").GetGuid();
        var recovered = desk.Jobs.Read(id, exchange.Call.OperationId!.Value)!;
        Expect(recovered is { Outcome: "Uncertain", Phase: "Interrupted", ExitCode: null, Cleanup: "Unconfirmed" }
            && recovered.JobId == original && !desk.Jobs.HasActive(id) && File.ReadAllText(Path.Combine(root, "starts")) == "x",
            "Missing terminal result was fabricated or replayed.");
        Console.WriteLine("PASS abrupt host exit leaves an interrupted job without replay");
    }

    internal static async Task RunAsync(CancellationToken token)
    {
        using var files = new WorkspaceFixture();
        await files.PrepareAsync(token);
        var path = Path.Combine(files.Home, "conversations");
        var store = new ConversationStore(path);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(token);
        var slot = new WorkspaceSlot(await files.CatalogAsync(token));
        await using var lease = await slot.AcquireAsync(token);
        var jobs = new BackgroundJobs(path, new DeskUpdates(), shutdown.Token, NullLogger.Instance);
        await using var session = await lease.Host.OpenAsync("alpha", "main", cancellationToken: token);
        using var turn = store.Begin(session.Target, "Build", editing: true);
        var id = turn.Snapshot.ConversationId;
        var tools = jobs.Bind(turn.Snapshot, Filter, lease);
        try
        {
            var starts = 0;
            const string command = """
                printf x >> starts
                printf 'out:%020000d:FINAL-OUT' 1
                printf 'err:%020000d:FINAL-ERR' 2 >&2
                exit 7
                """;
            var loseReply = tools with
            {
                Start = async (call, request, ct) =>
                {
                    var pending = store.Recent(id).Single().Result.Steps[0].Exchanges.Single();
                    Expect(pending.Call.OperationId.HasValue && pending.Call == call && pending.Result.Status == ToolStatus.Uncertain,
                        "Operation identity must be durable before dispatch.");
                    ++starts;
                    await tools.Start(call, request, ct);
                    throw new IOException("Drop acknowledgement after acceptance.");
                }
            };
            var model = new RecordingModel(
                [.. Call("same", JsonSerializer.Serialize(new { command }), "start_job"), new ResponseCompleted()],
                [new TextDelta("Accepted."), new ResponseCompleted()]);
            var result = await new AgentLoop(model, WorkspaceTools.Create(session, true, Filter.Json, loseReply)).RunAsync(turn, token);
            var submitted = result.Steps[0].Exchanges.Single();
            var operation = submitted.Call.OperationId!.Value;
            var jobId = JsonElement.Parse(submitted.Result.Content).GetProperty("data").GetProperty("jobId").GetGuid();
            await jobs.DrainAsync().WaitAsync(token);
            var duplicate = await tools.Start(submitted.Call, new(command), token);
            var conflict = await tools.Start(submitted.Call, new("touch unexpected"), token);
            Expect(conflict.Status == ToolStatus.Uncertain && !File.Exists(Path.Combine(files.First, "unexpected")),
                "Reused an operation identity for a different command.");
            var job = jobs.Read(id, operation)!;
            var status = JsonElement.Parse(tools.Query(new(jobId)).Content).GetProperty("data");
            Expect(result.Status == TurnStatus.Completed && starts == 1 && job.JobId == jobId &&
                JsonElement.Parse(duplicate.Content).GetProperty("data").GetProperty("jobId").GetGuid() == jobId &&
                job is { ExitCode: 7, Cleanup: "Complete", Outcome: "Completed" } &&
                File.ReadAllText(Path.Combine(files.First, "starts")) == "x", "Lost response caused replay.");
            Expect(status.GetProperty("gap").GetBoolean() && status.GetProperty("outputTruncated").GetBoolean() &&
                status.GetProperty("stdout").GetString() is { } stdout && stdout.StartsWith("out:", StringComparison.Ordinal)
                && stdout.EndsWith("FINAL-OUT", StringComparison.Ordinal) &&
                status.GetProperty("stderr").GetString()!.EndsWith("FINAL-ERR", StringComparison.Ordinal) &&
                tools.Query(new(jobId, long.MaxValue)) is { Status: ToolStatus.Failed, Content: "Output cursor is ahead of this job." } &&
                tools.Query(new(null, 1)).Status == ToolStatus.Failed &&
                tools.Query(new(Guid.NewGuid())).Status == ToolStatus.Failed, "Lost summary, error or cursor gap.");
            foreach (var name in new[] { "stdout.log", "stderr.log" })
            {
                using var input = new StreamReader(jobs.Download(id, operation, name, out _)!);
                var actual = await input.ReadToEndAsync(token);
                var expected = name == "stdout.log" ? "out:" + new string('0', 19999) + "1:FINAL-OUT"
                    : "err:" + new string('0', 19999) + "2:FINAL-ERR";
                Expect(actual == expected, "Truncated archived output.");
            }
            using var missing = store.Begin(session.Target, "No acknowledgement", editing: true);
            var absent = jobs.Bind(missing.Snapshot, Filter, lease) with { Start = (_, _, _) => throw new IOException() };
            var unconfirmed = new RecordingModel([.. Call("same", """{"command":"exit 0"}""", "start_job"), new ResponseCompleted()]);
            await new AgentLoop(unconfirmed, WorkspaceTools.Create(session, true, Filter.Json, absent)).RunAsync(missing, token);
            Expect(missing.Snapshot.NeedsReview && unconfirmed.Requests.Count == 1 && absent.Query(new(jobId)).Status == ToolStatus.Failed &&
                jobs.Download(missing.Snapshot.ConversationId, operation, "stdout.log", out _) is null &&
                jobs.Download(id, operation, "../job.json", out _) is null, "Unverified operation or cross-conversation query.");
            Console.WriteLine("PASS lost receipt, duplicate admission, unknown submission, isolated cursors, head/tail and full logs");
            // Same UUIDv7 timestamp, deliberately decreasing random bits.
            var first = NewCall() with { OperationId = Guid.Parse("ffffffff-fffe-7fff-bfff-ffffffffffff") };
            var second = NewCall() with { OperationId = Guid.Parse("ffffffff-fffe-7000-8000-000000000001") };
            var older = JobId(await tools.Start(first, new("true"), token));
            var newest = JobId(await tools.Start(second, new("true"), token));
            Expect(JobId(tools.Query(new())) == newest, "Latest job followed UUID order.");
            await jobs.DrainAsync().WaitAsync(token);
            var reopened = new BackgroundJobs(path, new DeskUpdates(), shutdown.Token, NullLogger.Instance)
                .Bind(turn.Snapshot, Filter, lease);
            Expect(JobId(reopened.Query(new())) == newest && JobId(reopened.Query(new(older))) == older,
                "Admission order or explicit job lookup changed after restart.");
            Console.WriteLine("PASS same-millisecond admission order and explicit job lookup after restart");

            static Guid JobId(ToolResult result)
            {
                return JsonElement.Parse(result.Content).GetProperty("data").GetProperty("jobId").GetGuid();
            }
            await CancelAsync(files, jobs, tools, id, token);
            CheckLog(files);
            var deadline = NewCall();
            await tools.Start(deadline, new("printf early; sleep 30; touch late", TimeoutSeconds: 1), token);
            await jobs.DrainAsync().WaitAsync(token);
            Expect(jobs.Read(id, deadline.OperationId!.Value) is { Outcome: "TimedOut", Cleanup: "Complete", Stdout.Head: "early" }
                && !File.Exists(Path.Combine(files.First, "late")), "Timeout lost logs or failed to drain.");
            var noArtifact = NewCall();
            await tools.Start(noArtifact, new("true", Artifact: ".git/config"), token);
            await jobs.DrainAsync().WaitAsync(token);
            Expect(jobs.Read(id, noArtifact.OperationId!.Value) is { ExitCode: 0, ArtifactBytes: null, Error: not null } &&
                jobs.Download(id, noArtifact.OperationId.Value, "artifact.bin", out _) is null, "Private artifact exposed.");
            var denied = await session.BashAsync("touch over-limit", timeoutSeconds: 601, cancellationToken: token);
            Expect(denied.Outcome == "Rejected" && !File.Exists(Path.Combine(files.First, "over-limit")),
                "Foreground timeout cap changed.");
            Console.WriteLine("PASS child cleanup, timeout, private artifacts, bounded logs and split credential filtering");
        }
        finally
        {
            await shutdown.CancelAsync();
            await jobs.DrainAsync();
        }
    }

    private static ToolCall NewCall()
    {
        return new("same", "start_job", "{}") { OperationId = Guid.CreateVersion7() };
    }

    private static async Task CancelAsync(WorkspaceFixture files, BackgroundJobs jobs, JobTools tools, Guid id,
        CancellationToken token)
    {
        const string command = """
            (
                pid=$BASHPID
                if [[ -f /proc/$pid/winpid ]]; then read -r pid < /proc/$pid/winpid; fi
                printf '%s' "$pid" > pid
                touch active
                while [[ ! -f release ]]; do sleep 0.05; done
                touch unexpected
            ) &
            wait
            """;
        var call = NewCall();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        await tools.Start(call, new(command), deadline.Token);
        await deadline.CancelAsync();
        while (!File.Exists(Path.Combine(files.First, "active")))
            await Task.Delay(40, token);
        var job = jobs.Read(id, call.OperationId!.Value)!;
        var pid = int.Parse(File.ReadAllText(Path.Combine(files.First, "pid")), CultureInfo.InvariantCulture);
        using var child = Process.GetProcessById(pid);
        Expect(!child.HasExited && job.Active && jobs.Cancel(id, job.OperationId, job.JobId) &&
            !jobs.Cancel(id, job.OperationId, job.JobId), "Cancel identity or turn token leaked.");
        await jobs.DrainAsync().WaitAsync(token);
        File.WriteAllText(Path.Combine(files.First, "release"), "");
        await child.WaitForExitAsync(token);
        Expect(!File.Exists(Path.Combine(files.First, "unexpected")) &&
            jobs.Read(id, job.OperationId) is { Outcome: "Cancelled", Cleanup: "Complete" }, "Orphaned child.");
    }

    private static void CheckLog(WorkspaceFixture files)
    {
        var path = Path.Combine(files.Home, "log");
        using var log = new JobLog(path, Filter);
        log.Append("first private-");
        Expect(log.Window().Head == "first ", "Exposed a credential prefix.");
        log.Append("token \ud83d");
        log.Append("\ude00 ");
        var chunk = new string('a', 4096);
        for (var i = 0; i < 2050; ++i)
            log.Append(chunk);
        log.Append("unique last line");
        log.Dispose();
        Expect(new FileInfo(path).Length <= 8 * 1024 * 1024 && log.Window() is { Incomplete: true } window &&
            window.Head.StartsWith("first [redacted] 😀 ", StringComparison.Ordinal) &&
            window.Tail.EndsWith("unique last line", StringComparison.Ordinal), "Unbounded log or split secret.");
    }
}
