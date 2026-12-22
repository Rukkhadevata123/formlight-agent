using System.Security.Cryptography;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using Formlight.Execution;
using Formlight.Execution.Processes;

namespace Formlight.Agent.Web.Hosting.Jobs;

// The desk owns these calls until cleanup. Model deadlines and circuit cancellation only govern admission.
internal sealed class BackgroundJobs(LocalWorkspaceHost host, string conversations, DeskUpdates updates,
    CancellationToken shutdown, ILogger log)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Running> _live = [];
    private readonly JobArchive _archive = new(conversations);

    internal JobTools Bind(TurnRecord turn, OutputRedactor filter)
    {
        return new((call, request, token) => Submit(turn, call, request, filter, token),
            (call, request) => Find(turn, call, request), query => Query(turn, query));
    }

    internal bool HasActive(Guid conversation)
    {
        lock (_gate)
            return _live.Values.Any(item => item.Record.ConversationId == conversation);
    }

    internal void Delete(Guid conversation)
    {
        _archive.Delete(conversation);
    }

    internal JobRecord? Read(Guid conversation, Guid operation)
    {
        try
        {
            lock (_gate)
            {
                if (_live.TryGetValue(operation, out var running))
                    return running.Record.ConversationId == conversation ? running.Snapshot() : null;
            }
            var saved = _archive.Read(conversation, operation);
            // A circuit can refresh between the dispatch checkpoint and publication of a live job.
            if (saved?.Phase == "Interrupted")
            {
                lock (_gate)
                {
                    if (_live.TryGetValue(operation, out var running) && running.Record.ConversationId == conversation)
                        return running.Snapshot();
                }
                return _archive.Read(conversation, operation);
            }
            return saved;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException
            or UnauthorizedAccessException or WorkspaceException)
        {
            log.LogWarning("Cannot read operation {Operation} ({Error})", operation, error.GetType().Name);
            return null;
        }
    }

    private static string Fingerprint(JobRequest request)
    {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
    }

    private ToolResult? Find(TurnRecord turn, ToolCall call, JobRequest request)
    {
        var saved = Read(turn.ConversationId, call.OperationId!.Value);
        return saved is not null && saved.Target == turn.Target && saved.TurnId == turn.TurnId &&
            saved.ToolCallId == call.Id && saved.RequestHash == Fingerprint(request) ? Report(saved, new()) : null;
    }

    private ToolResult Query(TurnRecord turn, JobQuery query)
    {
        if (query.JobId is null && (query.StdoutCursor > 0 || query.StderrCursor > 0))
            return new(ToolStatus.Failed, "Supply job_id when resuming an output cursor.");
        foreach (var operation in _archive.Operations(turn.ConversationId).OrderDescending())
        {
            var job = Read(turn.ConversationId, operation);
            if (job is null && query.JobId is null)
                return new(ToolStatus.Uncertain, "Cannot verify the latest job. Do not retry.");
            if (job?.Target == turn.Target && (query.JobId is null || job.JobId == query.JobId))
                return Report(job, query);
        }
        return new(ToolStatus.Failed, "No matching job in this conversation.");
    }

    private static ToolResult Report(JobRecord job, JobQuery query)
    {
        if (query.StdoutCursor > job.Stdout.Cursor || query.StderrCursor > job.Stderr.Cursor)
            return new(ToolStatus.Failed, "Output cursor is ahead of this job.");
        var (stdout, stdoutGap) = job.Stdout.Since(query.StdoutCursor);
        var (stderr, stderrGap) = job.Stderr.Since(query.StderrCursor);
        var gap = stdoutGap || stderrGap;
        var incomplete = job.Stdout.Incomplete || job.Stderr.Incomplete;
        var text = JsonSerializer.Serialize(new
        {
            data = new
            {
                job.JobId,
                job.OperationId,
                job.Phase,
                job.ExitCode,
                job.Artifact,
                job.ArtifactBytes,
                stdoutCursor = job.Stdout.Cursor,
                stderrCursor = job.Stderr.Cursor,
                gap,
                logIncomplete = incomplete,
                outputTruncated = gap || incomplete,
                stdout,
                stderr
            },
            job.CallId,
            outcome = job.Outcome ?? "Accepted",
            job.Cleanup,
            job.Error
        }, JsonSerializerOptions.Web);
        return new(job.Outcome == "Uncertain" ? ToolStatus.Uncertain : ToolStatus.Completed, text);
    }

    private Task<ToolResult> Submit(TurnRecord turn, ToolCall call, JobRequest request, OutputRedactor filter,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var id = call.OperationId!.Value;
        var job = new JobRecord(turn.ConversationId, turn.TurnId, call.Id, id, Guid.CreateVersion7(), turn.Target,
            DateTimeOffset.UtcNow, Fingerprint(request), request.Artifact, LogWindow.Empty, LogWindow.Empty);
        lock (_gate)
        {
            shutdown.ThrowIfCancellationRequested();
            if (_live.Count >= 16)
                return Task.FromResult(new ToolResult(ToolStatus.Failed, "Background job limit reached."));
            if (!_archive.Reserve(job))
                return Task.FromResult(Find(turn, call, request) ?? new ToolResult(ToolStatus.Uncertain, "Existing unverified operation."));
            var running = new Running(job, shutdown);
            _live.Add(id, running);
            running.Completion = RunAsync(running, request, filter);
        }
        updates.Signal();
        return Task.FromResult(Report(job, new()));
    }

    internal bool Cancel(Guid conversation, Guid operation, Guid expectedJob)
    {
        lock (_gate)
        {
            if (!_live.TryGetValue(operation, out var run) || run.Record.ConversationId != conversation ||
                run.Record.JobId != expectedJob || run.Stop.IsCancellationRequested || run.Call?.Completion.IsCompleted == true)
            {
                return false;
            }
            _ = run.Stop.CancelAsync();
        }
        updates.Signal();
        return true;
    }

    internal Task DrainAsync()
    {
        lock (_gate)
            return Task.WhenAll(_live.Values.Select(item => item.Completion));
    }

    internal FileStream? Download(Guid conversation, Guid operation, string file, out string name)
    {
        var record = Read(conversation, operation);
        name = file == "artifact.bin" && record?.Artifact is { } path ? Path.GetFileName(path) : file;
        return record is null ? null : _archive.Download(record, file);
    }

    private async Task RunAsync(Running run, JobRequest request, OutputRedactor filter)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var record = run.Record;
        try
        {
            record = await ExecuteAsync(run, request, filter);
        }
        catch (Exception error)
        {
            log.LogWarning("Background job {Job} stopped ({Error})", record.JobId, error.GetType().Name);
            var started = run.Call is not null;
            record = run.Record with
            {
                Outcome = started ? "Uncertain" : error is OperationCanceledException ? "Cancelled" : "Failed",
                Cleanup = started ? "Unconfirmed" : "NotStarted",
                Error = started ? "无法确认执行结果，请检查工作区。" : "后台任务未启动。"
            };
        }
        try
        {
            _archive.Save(record with
            {
                Finished = DateTimeOffset.UtcNow,
                Phase = "Finished",
                Stdout = run.Output?.Window() ?? LogWindow.Empty,
                Stderr = run.Error?.Window() ?? LogWindow.Empty
            });
        }
        catch (Exception error)
        {
            // The durable admission will be shown as interrupted, never as a successful build.
            log.LogError("Failed to finalize operation {Operation} ({Error})", record.OperationId, error.GetType().Name);
        }
        finally
        {
            lock (_gate)
                _live.Remove(record.OperationId);
            run.Stop.Dispose();
            updates.Signal();
        }
    }

    private async Task<JobRecord> ExecuteAsync(Running run, JobRequest request, OutputRedactor filter)
    {
        var token = run.Stop.Token;
        var job = run.Record;
        var path = _archive.PathFor(job.ConversationId, job.OperationId);
        using var output = new JobLog(Path.Combine(path, "stdout.log"), filter);
        using var error = new JobLog(Path.Combine(path, "stderr.log"), filter);
        long? bytes = null;
        var capture = new BashCapture((chunk, stderr) =>
        {
            (stderr ? error : output).Append(chunk);
            updates.Signal();
        }, job.Artifact, stream => bytes = JobArchive.CopyArtifact(stream, path));

        var session = await host.OpenJobAsync(job.Target, token);
        try
        {
            var call = session.Bash(request.Command, request.Workdir, request.TimeoutSeconds, token, capture);
            job = job with { CallId = call.Key.CallId, RunId = call.Key.RunId, SessionNumber = session.Display?.Number };
            lock (_gate)
            {
                run.Record = job;
                run.Call = call;
                run.Output = output;
                run.Error = error;
            }
            updates.Signal();
            try { _archive.Save(job); }
            catch (Exception ex)
            {
                log.LogWarning("Could not checkpoint call {Call} ({Error})", job.CallId, ex.GetType().Name);
            }
            var phase = call.Phase;
            while (!call.Completion.IsCompleted)
            {
                await Task.WhenAny(call.Completion, Task.Delay(250));
                if (phase != call.Phase)
                {
                    phase = call.Phase;
                    updates.Signal();
                }
            }
            var result = await call.Completion;
            return job with
            {
                Outcome = result.Outcome.ToString(),
                Cleanup = result.Cleanup.ToString(),
                ExitCode = result.Value?.ExitCode,
                ArtifactBytes = capture.ArtifactSaved ? bytes : null,
                Error = result.Error ?? (capture.OutputIncomplete ? "日志采集不完整。" :
                    job.Artifact is not null && result.Value?.ExitCode == 0 && !capture.ArtifactSaved
                        ? "未取得指定产物，请检查文件路径、类型和大小。" : null)
            };
        }
        finally { await session.CloseAsync(); }
    }

    private sealed class Running(JobRecord record, CancellationToken shutdown)
    {
        internal JobRecord Record { get; set; } = record;
        internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        internal Task Completion { get; set; } = Task.CompletedTask;
        internal ExecutionCall<BashResult>? Call { get; set; }
        internal JobLog? Output { get; set; }
        internal JobLog? Error { get; set; }

        internal JobRecord Snapshot()
        {
            return Record with
            {
                Phase = Stop.IsCancellationRequested ? "Cancelling" :
                    Call?.Phase == CallPhase.Finished ? "Saving" : Call?.Phase.ToString() ?? "Submitting",
                Stdout = Output?.Window() ?? LogWindow.Empty,
                Stderr = Error?.Window() ?? LogWindow.Empty
            };
        }
    }
}
