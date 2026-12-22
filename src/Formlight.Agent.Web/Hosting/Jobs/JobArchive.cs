using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting.Jobs;

internal sealed record JobRecord(Guid ConversationId, Guid TurnId, string ToolCallId, Guid OperationId, Guid JobId,
    WorkspaceBinding Target, DateTimeOffset Submitted, string RequestHash, string? Artifact, LogWindow Stdout, LogWindow Stderr,
    string Phase = "Submitting", Guid? RunId = null, Guid? CallId = null, long? SessionNumber = null,
    DateTimeOffset? Finished = null, string? Outcome = null, string? Cleanup = null, int? ExitCode = null,
    string? Error = null, long? ArtifactBytes = null)
{
    internal bool Active => Outcome is null;
}

// A pre-dispatch receipt and its final replacement. Never use the persisted request as an executable queue.
internal sealed class JobArchive(string conversations)
{
    private readonly string _root = Path.Combine(conversations, ".jobs");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private string Folder(Guid conversation)
    {
        return Path.Combine(_root, conversation.ToString("N"));
    }

    internal string PathFor(Guid conversation, Guid operation)
    {
        var path = Path.Combine(Folder(conversation), operation.ToString("N"));
        ProjectWorkspace.RejectLinksInPath(path);
        return path;
    }

    internal bool Reserve(JobRecord job)
    {
        var path = PathFor(job.ConversationId, job.OperationId);
        WorkspaceStorage.CreateDirectory(_root);
        WorkspaceStorage.CreateDirectory(Folder(job.ConversationId));
        if (!WorkspaceStorage.CreateDirectory(path))
            return false;
        Save(job);
        return true;
    }

    internal void Save(JobRecord job)
    {
        var path = PathFor(job.ConversationId, job.OperationId);
        var temp = Path.Combine(path, "writing.tmp");
        var file = Path.Combine(path, "job.json");
        using (var output = WorkspaceStorage.CreateFile(temp))
        {
            JsonSerializer.Serialize(output, job, Json);
            output.Flush(flushToDisk: true);
        }
        if (File.Exists(file))
            File.Replace(temp, file, null);
        else
            File.Move(temp, file);
    }

    internal JobRecord? Read(Guid conversation, Guid operation)
    {
        var path = Path.Combine(PathFor(conversation, operation), "job.json");
        ProjectWorkspace.RejectLinksInPath(path);
        if (!File.Exists(path))
            return null;
        using var input = ReadOnlyFile.OpenRead(path);
        var job = JsonSerializer.Deserialize<JobRecord>(input, Json);
        if (job is null || job.ConversationId != conversation || job.OperationId != operation || job.JobId == Guid.Empty ||
            job.Stdout.Cursor < job.Stdout.Head.Length + job.Stdout.Tail.Length ||
            job.Stderr.Cursor < job.Stderr.Head.Length + job.Stderr.Tail.Length)
        {
            throw new InvalidDataException("Mismatched job record.");
        }
        if (job.Active)
        {
            job = job with
            {
                Phase = "Interrupted",
                Outcome = "Uncertain",
                Cleanup = "Unconfirmed",
                Error = "宿主中断，无法确认执行结果。请检查工作区，未自动重试。"
            };
        }
        return job;
    }

    internal IEnumerable<Guid> Operations(Guid conversation)
    {
        var path = Folder(conversation);
        ProjectWorkspace.RejectLinksInPath(path);
        if (Directory.Exists(path))
        {
            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                if (Guid.TryParseExact(Path.GetFileName(directory), "N", out var id))
                    yield return id;
            }
        }
    }

    internal static long CopyArtifact(Stream input, string directory)
    {
        const int limit = 16 * 1024 * 1024;
        var length = input.Length;
        if (length > limit)
            throw new IOException("Artifact exceeds the 16 MiB limit.");
        using var file = WorkspaceStorage.CreateFile(Path.Combine(directory, "artifact.bin"));
        var buffer = new byte[65536];
        while (file.Position < length)
        {
            var count = (int)Math.Min(buffer.Length, length - file.Position);
            input.ReadExactly(buffer.AsSpan(0, count));
            file.Write(buffer, 0, count);
        }
        file.Flush(flushToDisk: true);
        return length;
    }

    internal FileStream? Download(JobRecord job, string file)
    {
        if (job.Active || file is not ("stdout.log" or "stderr.log" or "artifact.bin") ||
            file == "artifact.bin" && job.ArtifactBytes is null)
        {
            return null;
        }
        var path = Path.Combine(PathFor(job.ConversationId, job.OperationId), file);
        ProjectWorkspace.RejectLinksInPath(path);
        return File.Exists(path) ? ReadOnlyFile.OpenRead(path) : null;
    }

    internal void Delete(Guid conversation)
    {
        foreach (var operation in Operations(conversation))
        {
            var directory = PathFor(conversation, operation);
            foreach (var file in new[] { "job.json", "stdout.log", "stderr.log", "artifact.bin", "writing.tmp" })
            {
                var path = Path.Combine(directory, file);
                ProjectWorkspace.RejectLinksInPath(path);
                File.Delete(path);
            }
            Directory.Delete(directory);
        }
        if (Directory.Exists(Folder(conversation)))
            Directory.Delete(Folder(conversation));
    }
}
