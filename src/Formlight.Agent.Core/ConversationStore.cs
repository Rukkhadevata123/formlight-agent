using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Durable observations about a workspace. Never include a session handle or credentials.</summary>
public sealed record WorkspaceBinding(string ProjectId, string WorkspaceId, string? Branch, string? Commit,
    string Host, string? DirectoryId = null, string? RepositoryId = null)
{
    /// <summary>Verify the Git reference selected by the host during discovery.</summary>
    public void Verify(string? expectedBranch, string? expectedCommit)
    {
        if (expectedBranch is not null && Branch != expectedBranch || expectedCommit is not null && Commit != expectedCommit)
            throw new InvalidDataException("The workspace Git state does not match the host's selection.");
    }
}

/// <summary>An instruction accepted for the next request. Cancellation can prevent its delivery.</summary>
public sealed record TurnInstruction(int RequestNumber, string Text)
{
    /// <summary>Stable while an instruction can still be withdrawn.</summary>
    public Guid Id { get; init; }
}

/// <summary>A follow-up accepted during a turn. History alone never authorizes dispatch.</summary>
public sealed record FollowUp(Guid Id, string Text);

/// <summary>One replayable record of facts, never a queue of work to execute.</summary>
public sealed record TurnRecord(Guid ConversationId, Guid TurnId, int Sequence, DateTimeOffset StartedAt,
    WorkspaceBinding Target, string Prompt, bool Editing, Guid? ReviewedTurn,
    ImmutableArray<TurnInstruction> Instructions, TurnResult Result, string? Model = null, string? ReasoningEffort = null)
{
    /// <summary>Admission-time evidence for a read-only review, independent of uncertain-write confirmation.</summary>
    public ReviewScope? Review { get; init; }

    /// <summary>Read-only planning, distinct from Git review.</summary>
    public bool Planning { get; init; }
    /// <summary>Latest durable goal.</summary>
    public TaskPlan? Plan { get; init; }
    /// <summary>Requests reserved from the goal budget for this turn.</summary>
    public int PlanReservation { get; init; }

    /// <summary>Immutable text inherited from a fork. No live execution or diagnostics belong to it.</summary>
    public InheritedTurn? Inherited { get; init; }

    /// <summary>Stable source for explicit references, even when the conversation advances.</summary>
    [JsonIgnore]
    public TurnLocation Location => new(ConversationId, TurnId, Sequence);

    /// <summary>Only published final text is available for quoting.</summary>
    [JsonIgnore]
    public string? Answer => Inherited?.Answer ?? (Result.Status == TurnStatus.Completed ? Result.Steps.LastOrDefault()?.Text : null);

    /// <summary>Descriptions only. History cannot reattach files or images.</summary>
    public ImmutableArray<string> AttachmentLabels { get; init; } = [];

    /// <summary>Safe per-turn settings, with no prompt or credentials.</summary>
    public ImmutableArray<EffectiveSetting> Settings { get; init; } = [];

    /// <summary>Messages collected for a single subsequent prompt in acceptance order.</summary>
    public ImmutableArray<FollowUp> FollowUps { get; init; } = [];

    /// <summary>Optimistic revision of unsent follow-up messages.</summary>
    public int QueueVersion { get; init; }

    /// <summary>Questions and user decisions retained across an idle wait.</summary>
    public ImmutableArray<HumanQuestion> Questions { get; init; } = [];

    /// <summary>Explicit opt-in for the originating turn's background jobs.</summary>
    public bool AutoJobContinue { get; init; }
    /// <summary>Effective request limit at admission.</summary>
    public int RequestLimit { get; init; }
    /// <summary>Job events accepted under the conversation writer.</summary>
    public ImmutableArray<BackgroundCompletion> JobEvents { get; init; } = [];
    /// <summary>Non-null for a bounded read-only automatic successor.</summary>
    public Guid? AutomaticJob { get; init; }

    /// <summary>This prompt was started by the previous live turn's completion.</summary>
    public bool FromQueue { get; init; }

    /// <summary>All earlier turns, independent of the history page currently loaded.</summary>
    public CostSummary? PriorCosts { get; init; }

    /// <summary>Bound the number of individual messages and checkpoint writes per batch.</summary>
    public const int MessageLimit = 16;

    /// <summary>Remaining UTF-16 units for another correction or queued message, including join separators.</summary>
    public int Remaining(bool queue)
    {
        if ((queue ? FollowUps.Length : Instructions.Length) >= MessageLimit)
            return 0;
        var used = queue ? FollowUps.Sum(i => i.Text.Length + 2) : Instructions.Sum(i => i.Text.Length);
        return Math.Max(0, 8192 - used);
    }

    /// <summary>Whether a dispatch lacks a confirmed outcome.</summary>
    [JsonIgnore]
    public bool NeedsReview => Result.Steps.Any(s => s.Exchanges.Any(e => e.Result.Status == ToolStatus.Uncertain));
}

/// <summary>One directory per conversation and one replaceable snapshot per turn in a trusted, private directory.</summary>
public sealed partial class ConversationStore(string directory)
{
    private readonly string _root = Path.GetFullPath(directory);
    // Windows can reject a new handle while ReplaceFile publishes a checkpoint. Keep parsing,
    // serialization and flush outside this short critical section.
    private readonly Lock _publication = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter<TurnStatus>(allowIntegerValues: false),
            new JsonStringEnumConverter<ToolStatus>(allowIntegerValues: false)
        }
    };

    /// <summary>Read the most recent record of each conversation, without opening a workspace.</summary>
    public IEnumerable<TurnRecord> Latest()
    {
        RejectLink(_root);
        if (!Directory.Exists(_root))
            yield break;
        foreach (var path in Directory.EnumerateDirectories(_root))
        {
            if (Guid.TryParseExact(Path.GetFileName(path), "N", out var id) && Recent(id).FirstOrDefault() is { } record)
                yield return record;
        }
    }

    /// <summary>Read snapshots newest first. No execution state is restored.</summary>
    public IEnumerable<TurnRecord> Recent(Guid id)
    {
        var path = PathFor(id);
        RejectLink(_root);
        RejectLink(path);
        if (!Directory.Exists(path))
            throw new InvalidDataException("Unknown conversation.");
        // Replacement must not change the directory view while selecting the newest sequence.
        int count;
        lock (_publication)
            count = Directory.EnumerateFiles(path, "*.json").Count();
        for (var number = count; number > 0; --number)
            yield return ReadTurn(path, id, number);
    }

    /// <summary>Read a published turn by its one-based position without scanning all later snapshots.</summary>
    public TurnRecord At(Guid id, int sequence)
    {
        var path = PathFor(id);
        RejectLink(_root);
        RejectLink(path);
        return ReadTurn(path, id, sequence);
    }

    private TurnRecord ReadTurn(string path, Guid id, int sequence)
    {
        if (sequence < 1)
            throw new InvalidDataException("找不到这轮对话，请重新选择。");
        TurnRecord entry;
        try { entry = Load<TurnRecord>(FileFor(path, sequence)); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("找不到这轮对话，请重新选择。", error);
        }
        if (entry.Plan is { } plan)
        {
            TaskPlan.Validate(plan.Goal, plan.Acceptance, plan.Steps);
            if (plan.Scope != entry.Target || plan.Version == Guid.Empty || !Enum.IsDefined(plan.Status) ||
                plan.RemainingRequests is < 0 or > TaskPlan.DefaultBudget)
            {
                throw new InvalidDataException("Invalid saved plan scope or budget.");
            }
        }
        return entry.ConversationId == id && entry.Sequence == sequence && entry.TurnId != Guid.Empty
            ? entry : throw new InvalidDataException("Invalid conversation history.");
    }

    private int ReadFileBytes(string file, ref byte[] buffer)
    {
        lock (_publication)
        {
            RejectLink(file);
            using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = checked((int)input.Length);
            if (length > buffer.Length)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
            }
            input.ReadExactly(buffer, 0, length);
            return length;
        }
    }

    private T Load<T>(string file) where T : class
    {
        FileStream input;
        lock (_publication)
        {
            // File.Exists can report false during a Windows replacement. Open the snapshot directly.
            RejectLink(file);
            input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        using (input)
            return JsonSerializer.Deserialize<T>(input, Json) ?? throw new InvalidDataException("Invalid conversation data.");
    }

    /// <summary>Start a fresh turn, optionally continuing a conversation on a newly opened work session.</summary>
    public ConversationTurn Begin(WorkspaceBinding target, string prompt, bool editing = false, Guid? resume = null,
        Guid? reviewedTurn = null, bool confirmWorkspace = false, string? model = null, Guid? expectedLastTurn = null,
        string? reasoningEffort = null, bool fromQueue = false, HarnessPolicy? policy = null,
        ImmutableArray<string> attachmentLabels = default, ReviewScope? review = null,
        bool planning = false, Guid? planApproval = null, int requestLimit = 0, bool autoJobContinue = false, Guid? automaticJob = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        if (resume is null && ContextCheckpoint.Focus(prompt) is not null)
            throw new InvalidDataException("请在已有对话中使用 /compact。");
        var id = resume ?? Guid.NewGuid();
        var path = PathFor(id);
        if (resume.HasValue && !Directory.Exists(path))
            throw new InvalidDataException("Unknown conversation.");
        RejectLink(_root);
        RejectLink(path);
        if (!resume.HasValue)
        {
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(path);
            else
                Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var lease = Reserve(path);
        try
        {
            using var recent = Recent(id).GetEnumerator();
            var last = recent.MoveNext() ? recent.Current : null;
            if (resume.HasValue != (last is not null))
                throw new InvalidDataException("Missing or unexpected conversation history.");
            if (expectedLastTurn.HasValue && last?.TurnId != expectedLastTurn)
                throw new InvalidDataException("Conversation advanced. Refresh before sending another message.");
            if (last is not null)
                VerifyBinding(last.Target, target, confirmWorkspace);
            if (last?.NeedsReview == true && reviewedTurn != last.TurnId)
                throw new InvalidDataException($"Unverified tool result. Check history and the workspace before using --reviewed {last.TurnId:N}.");
            if (last?.NeedsReview != true && reviewedTurn.HasValue)
                throw new InvalidDataException("Unexpected or stale reviewed turn ID.");

            static bool Undelivered(TurnRecord previous, int? delivered)
            {
                return delivered is null || previous.Result.StepFor(delivered.Value) is not { Compaction: null };
            }
            ImmutableArray<HumanQuestion> questions = last is null ? [] : [.. last.Questions.Where(q => q.Pending ||
                Undelivered(last, q.DeliveredRequest)).Select(q => q with { DeliveredRequest = null })];
            ImmutableArray<BackgroundCompletion> jobEvents = last is null ? [] : [.. last.JobEvents.Where(e =>
                Undelivered(last, e.DeliveredRequest)).Select(e => e with { DeliveredRequest = null })];
            if (autoJobContinue && !editing)
                throw new InvalidDataException("Automatic job continuation requires an editing turn.");
            if (automaticJob is { } job)
            {
                if (last is null || expectedLastTurn != last.TurnId || !last.AutoJobContinue || last.Result.Status != TurnStatus.Completed ||
                    last.NeedsReview || last.Result.Evidence?.AnswerOnly == AnswerReason.User ||
                    last.Plan is { Status: not PlanStatus.Cleared } || !last.FollowUps.IsEmpty || !questions.IsEmpty ||
                    target != last.Target || editing || planning || review is not null || autoJobContinue ||
                    !jobEvents.Any(e => e.JobId == job && e.OriginTurn == last.TurnId && e.Outcome == "Completed" && e.Cleanup == "Complete"))
                {
                    throw new InvalidDataException("Automatic continuation no longer has a valid admission.");
                }
                requestLimit = Math.Min(requestLimit, last.RequestLimit - last.Result.RequestNumber);
                if (requestLimit < 2)
                    throw new InvalidDataException("No remaining request budget for automatic continuation.");
            }
            if (!jobEvents.IsEmpty && last!.Target != target)
                jobEvents = [];
            if (questions.Any(q => q.Blocking && q.Pending))
                throw new InvalidDataException("Answer or cancel the blocking question before continuing.");
            if (!questions.IsEmpty && last!.Target != target)
                throw new InvalidDataException("Question continuation requires the original workspace binding.");

            if (planning && (editing || review is not null || ContextCheckpoint.Focus(prompt) is not null))
                throw new InvalidDataException("Planning must be a separate read-only turn.");
            var plan = last?.Plan;
            var reservation = 0;
            if (editing && plan is { Status: not PlanStatus.Cleared })
            {
                if (planApproval != plan.Version || !plan.Matches(target))
                    throw new InvalidDataException("Confirm the latest plan in the same workspace and Git state before editing.");
                reservation = Math.Min(requestLimit, plan.RemainingRequests);
                if (reservation < 2)
                    throw new InvalidDataException("The goal request budget is exhausted. Clear the plan first.");
                plan = plan with
                {
                    Version = Guid.NewGuid(),
                    Status = PlanStatus.Active,
                    RemainingRequests = plan.RemainingRequests - reservation
                };
            }
            else if (planApproval.HasValue)
            {
                throw new InvalidDataException("Unexpected or stale plan confirmation.");
            }
            if (planning && plan is { Status: not PlanStatus.Cleared } && plan.Matches(target))
            {
                reservation = Math.Min(requestLimit, plan.RemainingRequests);
                if (reservation < 2)
                    throw new InvalidDataException("The goal request budget is exhausted. Clear the plan first.");
                plan = plan with
                {
                    Version = Guid.NewGuid(),
                    Status = PlanStatus.Draft,
                    RemainingRequests = plan.RemainingRequests - reservation
                };
            }
            else if (planning)
            {
                plan = null;
                reservation = requestLimit;
            }

            policy ??= HarnessPolicy.Default;
            var context = last is null ? ConversationContext.Empty : ConversationContext.Build(
                recent, policy, ReadMetadata(id), number => At(id, number));
            var entry = new TurnRecord(id, Guid.NewGuid(), (last?.Sequence ?? 0) + 1, DateTimeOffset.UtcNow,
                target, prompt, editing, reviewedTurn, [], new(TurnStatus.Interrupted, 0, [], "No final result recorded."),
                model, reasoningEffort)
            {
                Review = review,
                Planning = planning,
                Plan = plan,
                PlanReservation = reservation,
                Questions = questions,
                AutoJobContinue = autoJobContinue,
                AutomaticJob = automaticJob,
                RequestLimit = reservation > 0 ? reservation : requestLimit,
                JobEvents = jobEvents,
                FromQueue = fromQueue,
                Settings = policy.Report,
                AttachmentLabels = attachmentLabels.IsDefault ? [] : attachmentLabels,
                PriorCosts = last is null ? null : CostSummary.Include(last.Result, last.PriorCosts)
            };
            var file = FileFor(path, entry.Sequence);
            Save(file, entry, replace: false);
            return new ConversationTurn(lease, entry, context, policy, next => Save(file, next, replace: true), last?.Plan);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Publish a known job completion to the latest originating idle turn exactly once.</summary>
    public TurnRecord RecordJobCompletion(Guid id, Guid expectedTurn, BackgroundCompletion completion)
    {
        var path = PathFor(id);
        RejectLink(_root);
        RejectLink(path);
        using var lease = Reserve(path);
        var latest = Recent(id).First();
        if (latest.TurnId != expectedTurn || completion.OriginTurn != expectedTurn || !latest.AutoJobContinue)
            throw new InvalidDataException("Job continuation is no longer current or enabled.");
        if (latest.JobEvents.Any(e => e.JobId == completion.JobId))
            return latest;
        if (latest.JobEvents.Length >= 16)
            throw new InvalidDataException("Job event limit reached.");
        var next = latest with { JobEvents = latest.JobEvents.Add(completion) };
        Save(FileFor(path, latest.Sequence), next, replace: true);
        return next;
    }

    /// <summary>Resolve a question on the latest idle turn without starting a model or granting writes.</summary>
    public TurnRecord ResolveQuestion(Guid id, Guid expectedTurn, Guid question, string? answer)
    {
        var path = PathFor(id);
        RejectLink(_root);
        RejectLink(path);
        using var lease = Reserve(path);
        var latest = Recent(id).First();
        if (latest.TurnId != expectedTurn || latest.Questions.FirstOrDefault(q => q.Id == question) is not { } item)
            throw new InvalidDataException("Question or turn changed. Refresh before answering.");
        var next = latest with { Questions = latest.Questions.Replace(item, item.Resolve(answer)) };
        Save(FileFor(path, latest.Sequence), next, replace: true);
        return next;
    }

    /// <summary>Pause or clear the latest goal under the same exclusive lease as turn admission.</summary>
    public TurnRecord ChangePlan(Guid id, Guid expectedTurn, Guid version, PlanStatus status)
    {
        if (status is not (PlanStatus.Paused or PlanStatus.Cleared))
            throw new InvalidDataException("Only the user can pause or clear a goal.");
        var path = PathFor(id);
        RejectLink(_root);
        RejectLink(path);
        using var lease = Reserve(path);
        var latest = Recent(id).First();
        if (latest.TurnId != expectedTurn || latest.Plan is not { } plan ||
            plan.Version != version || plan.Status == PlanStatus.Cleared)
        {
            throw new InvalidDataException("The plan has changed. Refresh before changing it.");
        }
        var next = latest with { Plan = plan with { Version = Guid.NewGuid(), Status = status, Stop = "User" } };
        Save(FileFor(path, latest.Sequence), next, replace: true);
        return next;
    }

    /// <summary>Discard only the optional recording, under the same exclusive lease as turn admission.</summary>
    public void DeleteRecording(Guid conversationId, Guid turnId)
    {
        var path = PathFor(conversationId);
        RejectLink(_root);
        RejectLink(path);
        using var lease = Reserve(path);
        var record = Recent(conversationId).FirstOrDefault(r => r.TurnId == turnId);
        if (record?.Result.Recording is null)
            throw new InvalidDataException("该轮没有录制记录。");
        var cleared = record with { Result = record.Result with { Recording = null } };
        Save(FileFor(path, record.Sequence), cleared, replace: true);
    }

    /// <summary>Remove the confirmed conversation without touching a workspace or its recovery store.</summary>
    public void Delete(Guid id, Guid expectedLastTurn, ReadOnlySpan<SavedMemory> expectedNotes = default,
        int? expectedMetadataVersion = null)
    {
        var path = PathFor(id);
        RejectLink(_root);
        RejectLink(path);
        if (!Directory.Exists(path))
            throw new InvalidDataException("Unknown conversation.");
        var removed = Path.Combine(_root, $".deleting-{id:N}-{Guid.NewGuid():N}");
        int count;
        bool hasNotes;
        bool hasMetadata;
        using (Reserve(path))
        {
            var latest = Recent(id).FirstOrDefault() ?? throw new InvalidDataException("Missing conversation.");
            if (latest.TurnId != expectedLastTurn)
                throw new InvalidDataException("对话已有新消息，请重新确认。");
            count = latest.Sequence;
            // Leave an unexpected entry untouched, including any unrelated file or link.
            var marker = Path.Combine(path, "writer.lock");
            RejectLink(marker);
            var hasMarker = File.Exists(marker);
            if (hasMarker)
            {
                using var check = File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (check.Length != 0)
                    throw new InvalidDataException("Unexpected contents in the writer lock.");
            }
            hasNotes = File.Exists(Path.Combine(path, NotesFile));
            if (!expectedNotes.SequenceEqual(ReadNotes(id)))
                throw new InvalidDataException("对话记忆已更改，请重新确认删除。");
            var metadataPath = Path.Combine(path, MetadataFile);
            RejectLink(metadataPath);
            hasMetadata = File.Exists(metadataPath);
            var metadata = ReadMetadata(id);
            if (expectedMetadataVersion.HasValue && metadata.Version != expectedMetadataVersion.Value)
                throw new InvalidDataException("对话名称或状态已更改，请重新确认删除。");
            var expectedEntries = count + (hasMarker ? 1 : 0) + (hasNotes ? 1 : 0) + (hasMetadata ? 1 : 0);
            if (Directory.EnumerateFileSystemEntries(path).Count() != expectedEntries)
                throw new InvalidDataException("对话目录中存在额外文件，已停止删除。");
            for (var number = 1; number <= count; number++)
            {
                var file = FileFor(path, number);
                RejectLink(file);
                if (!File.Exists(file))
                    throw new InvalidDataException("对话记录不完整，已停止删除。");
            }
            // Publish the removal in one rename. A crash during cleanup cannot resurrect an older turn.
            lock (_publication)
                Directory.Move(path, removed);
        }
        for (var number = 1; number <= count; number++)
            File.Delete(FileFor(removed, number));
        if (hasNotes)
            File.Delete(Path.Combine(removed, NotesFile));
        if (hasMetadata)
            File.Delete(Path.Combine(removed, MetadataFile));
        File.Delete(Path.Combine(removed, "writer.lock"));
        Directory.Delete(removed);
    }

    private static FileStream Reserve(string path)
    {
        // Windows does not allow moving a directory with an open descendant.
        var leasePath = path + ".lock";
        RejectLink(leasePath);
        try
        {
            return new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException error)
        {
            throw new InvalidDataException("Cannot reserve conversation. Check for another active turn.", error);
        }
    }

    private static void VerifyBinding(WorkspaceBinding saved, WorkspaceBinding current, bool confirmed)
    {
        if (saved != current)
        {
            var reason = saved.Host != current.Host ? "host" :
                saved.DirectoryId != current.DirectoryId ? "directory" :
                saved.RepositoryId != current.RepositoryId ? "repository" :
                saved.ProjectId != current.ProjectId || saved.WorkspaceId != current.WorkspaceId
                    ? "project or workspace" : "Git branch or detached commit";
            throw new InvalidDataException($"Conversation {reason} changed. Reopen the original workspace or start a new conversation.");
        }
        if (current.DirectoryId is null && !confirmed)
            throw new InvalidDataException("Cannot verify the remote directory. Check the selected workspace and use --confirm-workspace.");
    }

    private void Save<T>(string file, T entry, bool replace)
    {
        // Flush a complete sibling before publishing it. A crash cannot splice two snapshots together.
        var temp = $"{file}.{Guid.NewGuid():N}.tmp";
        var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                JsonSerializer.Serialize(output, entry, Json);
                output.Flush(flushToDisk: true);
            }
            // On Windows an overlapping reader can deny Move(..., overwrite: true) even with FileShare.Delete.
            // Replace lets that reader finish on the original file while new readers see the next checkpoint.
            lock (_publication)
            {
                if (replace)
                    File.Replace(temp, file, null);
                else
                    File.Move(temp, file);
            }
        }
        catch
        {
            Discard(() => File.Delete(temp));
            throw;
        }
    }

    // Only for private staging entries we created. Never mask the original publication failure.
    private static void Discard(Action cleanup)
    {
        try { cleanup(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void RejectLink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
            throw new InvalidDataException("Unexpected link in conversation storage.");
    }

    private string PathFor(Guid id)
    {
        return Path.Combine(_root, id.ToString("N"));
    }

    private static string FileFor(string path, int sequence)
    {
        return Path.Combine(path, $"{sequence:D8}.json");
    }
}
