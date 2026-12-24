using System.Security.Cryptography;
using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Execution;
using Formlight.Execution.Processes;

namespace Formlight.Agent.Web.Hosting.Jobs;

// The desk owns these calls until cleanup. Model deadlines and circuit cancellation only govern admission.
internal sealed class BackgroundJobs(string conversations, DeskUpdates updates,
    CancellationToken shutdown, ILogger log)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Running> _live = [];
    private readonly JobArchive _archive = new(conversations);
    internal event Action<JobRecord>? Finished;

    internal JobTools Bind(TurnRecord turn, OutputRedactor filter, WorkspaceSlot.Lease lease)
    {
        return new((call, request, token) => Submit(turn, call, request, filter, lease, token),
            (call, request) => Find(turn, call, request), query => Query(turn, query));
    }

    internal bool HasActive(Guid conversation)
    {
        return ActiveCount(conversation) != 0;
    }

    internal int ActiveCount(Guid conversation)
    {
        lock (_gate)
            return _live.Values.Count(item => item.Record.ConversationId == conversation);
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
            saved.ToolCallId == call.Id && saved.RequestHash == Fingerprint(request) ? saved.ToToolResult(new()) : null;
    }

    private ToolResult Query(TurnRecord turn, JobQuery query)
    {
        if (query.JobId is null && (query.StdoutCursor > 0 || query.StderrCursor > 0))
            return new(ToolStatus.Failed, "Supply job_id when resuming an output cursor.");
        JobRecord? latest = null;
        var ambiguous = false;
        foreach (var operation in _archive.Operations(turn.ConversationId))
        {
            var job = Read(turn.ConversationId, operation);
            if (job is null && query.JobId is null)
                return new(ToolStatus.Uncertain, "Cannot verify the latest job. Do not retry.");
            if (job is null || job.Target != turn.Target)
                continue;
            if (query.JobId == job.JobId)
                return job.ToToolResult(query);
            if (latest is null || job.Admission > latest.Admission)
            {
                latest = job;
                ambiguous = false;
            }
            else if (job.Admission == latest.Admission)
            {
                ambiguous = true;
            }
        }
        return (query.JobId, latest, ambiguous) switch
        {
            (null, { }, true) => new(ToolStatus.Uncertain, "Cannot verify admission order. Supply job_id."),
            (null, { } found, false) => found.ToToolResult(query),
            _ => new(ToolStatus.Failed, "No matching job in this conversation.")
        };
    }

    private Task<ToolResult> Submit(TurnRecord turn, ToolCall call, JobRequest request, OutputRedactor filter,
        WorkspaceSlot.Lease lease, CancellationToken token)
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
            // Only the conversation owner admits jobs, and their directories are removed as a group.
            job = job with { Admission = checked(_archive.Operations(turn.ConversationId).Count() + 1) };
            if (!_archive.Reserve(job))
                return Task.FromResult(Find(turn, call, request) ?? new ToolResult(ToolStatus.Uncertain, "Existing unverified operation."));
            var running = new Running(job, shutdown);
            _live.Add(id, running);
            running.Completion = RunAsync(running, request, filter, lease.Retain());
        }
        updates.Signal();
        return Task.FromResult(job.ToToolResult(new()));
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

    private async Task RunAsync(Running run, JobRequest request, OutputRedactor filter, WorkspaceSlot.Lease lease)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var record = run.Record;
        try
        {
            await using (lease)
                record = await ExecuteAsync(run, request, filter, lease);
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
        var saved = false;
        try
        {
            record = record with
            {
                Finished = DateTimeOffset.UtcNow,
                Phase = "Finished",
                Stdout = run.Output?.Window() ?? LogWindow.Empty,
                Stderr = run.Error?.Window() ?? LogWindow.Empty
            };
            _archive.Save(record);
            saved = true;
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
        if (saved)
            Finished?.Invoke(record);
    }

    private async Task<JobRecord> ExecuteAsync(Running run, JobRequest request, OutputRedactor filter, WorkspaceSlot.Lease lease)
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

        var session = await lease.Host.OpenJobAsync(job.Target, token);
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
