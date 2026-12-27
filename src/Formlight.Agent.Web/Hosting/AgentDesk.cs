using System.Collections.Immutable;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Hosting.Git;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Hosting.Jobs;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

internal sealed record Submission(string Prompt, string Project, ProviderChoice Provider, bool Editing, Guid? ConversationId,
    Guid? ExpectedTurn, bool Reviewed, string? Effort = null, Checkout? Selection = null, bool Record = false, TurnInputs? Inputs = null,
    bool Planning = false, Guid? PlanApproval = null, bool AutoJobContinue = false, Guid? AutomaticJob = null,
    bool UseRole = false, bool AllowHistoryTransfer = false, RoleRoutes? ExpectedRoutes = null);

// One host owns the workspaces and running turns. Blazor circuits own only their subscriptions.
internal sealed class AgentDesk : IAsyncDisposable
{
    // Bound a single paste independently of the token budget for the complete model request.
    internal const int MaxPromptCharacters = 1024 * 1024;

    private readonly Lock _gate = new();
    // Readers must not race a directory rename. Always acquire this before _gate when both are needed.
    private readonly Lock _history = new();
    private readonly SemaphoreSlim _registry = new(1, 1);
    private readonly HashSet<Task> _preparing = [];
    private readonly HashSet<Task> _jobFollowUps = [];

    // Publish the summary and its live owner together. A completed entry holds no execution state.
    private sealed class Entry(ConversationSummary summary, ActiveTurn? owner = null, ProviderChoice? autoProvider = null, Checkout? autoWorkspace = null)
    {
        internal ConversationSummary Summary { get; } = summary with { Active = owner is not null };
        internal ActiveTurn? Owner => owner;
        internal ProviderChoice? AutoProvider => autoProvider;
        internal Checkout? AutoWorkspace => autoWorkspace;
        internal bool Preparing { get; set; }
        internal bool Busy => Preparing || Owner is not null;
    }

    private readonly Dictionary<Guid, Entry> _threads = [];
    private readonly Dictionary<string, List<ConversationSummary>> _unregistered = [];
    private readonly ConversationStore _store;
    private readonly HttpClient _http;
    private readonly GitReport? _gitReport;
    private readonly CancellationTokenSource _shutdown;
    private readonly ILogger<AgentDesk> _log;
    private readonly Func<TurnRecord, OutputRedactor, WorkspaceSlot.Lease, JobTools?> _bindJobs;

    internal WebOptions Options { get; }
    internal ProviderCatalog Providers { get; }

    internal Task<ModelDirectory> RefreshModelsAsync(ProviderChoice provider)
    {
        return Providers.RefreshAsync(provider, _http, _shutdown.Token);
    }

    internal async Task<ConnectivityReport> TestConnectionAsync(ProviderChoice provider, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, token);
        return await Providers.ProbeAsync(provider, _http, linked.Token);
    }
    internal DeskUpdates Updates { get; } = new();
    internal BackgroundJobs Jobs { get; }

    internal AgentDesk(WebOptions options, HttpMessageHandler handler, IHostApplicationLifetime lifetime, ILogger<AgentDesk> log,
        Func<TurnRecord, OutputRedactor, WorkspaceSlot.Lease, JobTools?>? bindJobs = null, GitReport? gitReport = null)
    {
        Options = options;
        _gitReport = gitReport;
        _log = log;
        Providers = options.Providers;
        Providers.Changed += Updates.Signal;
        _store = options.Home.Store;
        foreach (var item in _store.Latest())
        {
            if (item.Target.DirectoryId is not { } identity || item.Target.Host != $"local:{Environment.MachineName}" ||
                item.Target.WorkspaceId != "main")
            {
                continue;
            }
            if (options.Workspaces.Find(item.Target.ProjectId)?.Identity == identity)
            {
                _threads.Add(item.ConversationId, new(Describe(item)));
            }
            else
            {
                if (!_unregistered.TryGetValue(identity, out var pending))
                    _unregistered.Add(identity, pending = []);
                pending.Add(Describe(item));
            }
        }
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromDays(1) };
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        Jobs = new(options.Conversations, Updates, _shutdown.Token, _log);
        Jobs.Finished += JobFinished;
        _bindJobs = bindJobs ?? Jobs.Bind;
    }

    internal async Task<Checkout> RegisterAsync(Checkout preview, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, token);
        await _registry.WaitAsync(linked.Token);
        try
        {
            // Reopening a directory used with --root can reuse its original binding, never another directory's ID.
            _unregistered.TryGetValue(preview.Identity, out var pending);
            var existing = pending?.FirstOrDefault(t => Options.Workspaces.Find(t.Project) is null);
            if (existing is not null && Options.Workspaces.Find(preview.Id) is null)
                preview = preview with { Id = existing.Project };
            var selected = await Options.Workspaces.RegisterAsync(preview, linked.Token);
            if (pending is not null)
            {
                lock (_gate)
                {
                    foreach (var item in pending.Where(t => t.Project == selected.Id))
                        _threads.TryAdd(item.Id, new(item));
                }
                _unregistered.Remove(preview.Identity);
            }
            Updates.Signal();
            return selected;
        }
        finally { _registry.Release(); }
    }

    internal async Task ForgetAsync(string project, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, token);
        await _registry.WaitAsync(linked.Token);
        try
        {
            Options.Workspaces.Forget(project);
            Updates.Signal();
        }
        finally { _registry.Release(); }
    }

    private ConversationSummary Describe(TurnRecord record, ConversationSummary? previous = null, ConversationMetadata? metadata = null)
    {
        string? metadataError = null;
        if (metadata is null)
        {
            if (previous is not null)
            {
                metadata = new(previous.CustomTitle, previous.Pinned, previous.PinnedAt,
                    previous.Archived, previous.ArchivedAt, previous.MetadataVersion)
                { Selection = previous.Selection };
            }
            else
            {
                try { metadata = _store.ReadMetadata(record.ConversationId); }
                catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    _log.LogWarning("Conversation metadata for {Conversation} could not be read ({Error})",
                        record.ConversationId, error.GetType().Name);
                    metadata = ConversationMetadata.Empty;
                    metadataError = "对话元数据无法读取，已保留原文件。";
                }
            }
        }

        var promptTitle = _store.DerivePromptTitle(record, previous?.PromptTitle);
        var displayTitle = metadata.Title ?? promptTitle;
        return new(record.ConversationId, record.TurnId, displayTitle, record.Target.ProjectId, record.StartedAt,
            record.Model, false, metadataError, previous?.Revision ?? 0)
        {
            Review = record.Review?.Target,
            PromptTitle = promptTitle,
            CustomTitle = metadata.Title,
            Pinned = metadata.Pinned,
            PinnedAt = metadata.PinnedAt,
            Archived = metadata.Archived,
            ArchivedAt = metadata.ArchivedAt,
            Selection = metadata.Selection,
            MetadataVersion = metadata.Version
        };
    }

    internal ConversationSummary[] Threads()
    {
        lock (_gate)
        {
            return [.. _threads.Values.Select(t => t.Summary)
                .OrderBy(t => t.Archived)
                .ThenByDescending(t => !t.Archived && t.Pinned)
                .ThenByDescending(t => t.Archived ? t.ArchivedAt ?? t.Updated : t.Updated)
                .ThenByDescending(t => t.PinnedAt ?? DateTimeOffset.MinValue)
                .ThenBy(t => t.Id)];
        }
    }

    internal (ConversationSummary[] Threads, ActiveView? Active) View(Guid? selected)
    {
        lock (_gate)
            return (Threads(), selected.HasValue ? Current(selected.Value) : null);
    }

    internal Task<RecoveryTicket> ReviewPatchAsync(TurnLocation source, Guid change, CancellationToken token)
    {
        return WorkspaceRecovery.ReviewAsync(_store, RecoveryCheckout(source), source, change, token);
    }

    internal async Task<Formlight.Execution.Recovery.RecoveryRestoreResult> RestorePatchAsync(RecoveryTicket ticket)
    {
        // Once confirmed, finish independent of the circuit; the execution host owns cleanup.
        await _registry.WaitAsync(_shutdown.Token);
        Entry? reserved = null;
        try
        {
            Checkout checkout;
            lock (_history)
            {
                lock (_gate)
                {
                    checkout = RecoveryCheckout(ticket.Source);
                    reserved = _threads[ticket.Source.ConversationId];
                    reserved.Preparing = true;
                }
            }
            Updates.Signal();
            return await WorkspaceRecovery.RestoreAsync(_store, checkout, ticket, _shutdown.Token);
        }
        finally
        {
            lock (_gate)
            {
                reserved?.Preparing = false;
            }
            _registry.Release();
            Updates.Signal();
        }
    }

    private Checkout RecoveryCheckout(TurnLocation source)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(source.ConversationId, out var entry) || entry.Busy || entry.Summary.Archived)
                    throw new InvalidDataException("对话仍在运行、已归档或已删除。请在空闲时操作。");
                var turn = _store.At(source.ConversationId, source.Sequence);
                return turn.Location != source
                    ? throw new InvalidDataException("原轮次已变化。")
                    : Options.Workspaces.Find(turn.Target.ProjectId) ?? throw new InvalidDataException("原工作区不可用。");
            }
        }
    }

    internal TurnRecord[] Read(Guid id, int count)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.ContainsKey(id))
                    return [];
            }
            // Atomic checkpoints allow reading during a turn without blocking progress or cancellation.
            return [.. _store.Recent(id).Take(count).Reverse()];
        }
    }

    internal ActiveView? Current(Guid id)
    {
        lock (_gate)
            return _threads.GetValueOrDefault(id)?.Owner?.View();
    }

    // Page backwards from a known sequence only while the visible records are still current.
    internal TurnRecord[]? ReadEarlier(ConversationSummary expected, int before, int count)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (_threads.GetValueOrDefault(expected.Id)?.Summary != expected)
                    return null;
            }
            var start = Math.Max(1, before - count);
            return [.. Enumerable.Range(start, before - start).Select(n => _store.At(expected.Id, n))];
        }
    }

    // Load enough recent turns to cover a jump destination in an older page.
    internal TurnRecord[] ReadThrough(Guid id, int targetSequence, int minimumCount)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.ContainsKey(id))
                    return [];
            }
            var latest = _store.Recent(id).FirstOrDefault();
            if (latest is null)
                return [];
            var clamped = Math.Clamp(targetSequence, 1, latest.Sequence);
            var needed = Math.Max(minimumCount, latest.Sequence - clamped + 1);
            return [.. _store.Recent(id).Take(needed).Reverse()];
        }
    }

    internal ConversationSummary Rename(ConversationSummary expected, string? title)
    {
        return UpdateMetadata(expected, () => _store.Rename(expected.Id, expected.MetadataVersion, title));
    }

    internal void ChangePlan(Guid id, Guid turn, Guid version, PlanStatus status)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(id, out var current) || current.Busy || current.Summary.Archived ||
                    current.Summary.LastTurn != turn || Jobs.HasActive(id))
                {
                    throw new InvalidDataException("对话或后台任务仍在运行，或对话已更新。");
                }
                _store.ChangePlan(id, turn, version, status);
                _threads[id] = new(current.Summary with { Revision = current.Summary.Revision + 1 });
            }
        }
        Updates.Signal();
    }

    internal ConversationSummary SelectHistory(ConversationSummary expected, TurnLocation source, HistoryChoice choice)
    {
        return source.ConversationId != expected.Id ? throw new InvalidDataException("对话已切换。")
            : UpdateMetadata(expected, () => _store.SelectHistory(source, expected.MetadataVersion, choice));
    }

    internal ConversationSummary SetPinned(ConversationSummary expected, bool pinned)
    {
        return UpdateMetadata(expected, () => _store.SetPinned(expected.Id, expected.MetadataVersion, pinned));
    }

    internal ConversationSummary SetArchived(ConversationSummary expected, bool archived)
    {
        return UpdateMetadata(expected, () => archived && Jobs.HasActive(expected.Id)
            ? throw new InvalidDataException("后台任务仍在运行，请先停止任务或等待完成后再归档。")
            : _store.SetArchived(expected.Id, expected.MetadataVersion, archived));
    }

    private ConversationSummary UpdateMetadata(ConversationSummary expected, Func<ConversationMetadata> apply)
    {
        ConversationSummary updated;
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(expected.Id, out var current) || current.Busy)
                    throw new InvalidDataException("对话正在运行或已不存在，请稍后重试。");
                if (current.Summary.MetadataVersion != expected.MetadataVersion)
                    throw new InvalidDataException("对话名称或状态已在其他标签页更新，请核对后重试。");
                var metadata = apply();
                updated = current.Summary with
                {
                    Title = metadata.Title ?? current.Summary.PromptTitle,
                    CustomTitle = metadata.Title,
                    Pinned = metadata.Pinned,
                    PinnedAt = metadata.PinnedAt,
                    Archived = metadata.Archived,
                    ArchivedAt = metadata.ArchivedAt,
                    Selection = metadata.Selection,
                    MetadataVersion = metadata.Version,
                    Error = null,
                    Revision = current.Summary.Revision + 1
                };
                _threads[expected.Id] = new(updated);
            }
        }
        Updates.Signal();
        return updated;
    }

    internal bool CanQuote(ConversationQuote quote)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.ContainsKey(quote.Source.ConversationId))
                    return false;
            }
            try
            {
                _store.VerifyQuote(quote, destination: null);
                return true;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return false;
            }
        }
    }

    internal async Task<HistorySearchPage> SearchHistoryAsync(string query, Guid? conversationId = null,
        string? projectId = null, bool includeArchived = true, int offset = 0, int limit = 20,
        CancellationToken cancellationToken = default)
    {
        System.Collections.Immutable.ImmutableHashSet<Guid> allowed;
        lock (_gate)
            allowed = [.. _threads.Keys];
        var scope = new HistorySearchScope
        {
            ConversationId = conversationId,
            ProjectId = projectId,
            AllowedConversations = allowed,
            IncludeArchived = includeArchived
        };
        var request = new HistorySearchQuery(query, scope, offset, limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellationToken);
        return await Task.Run(() => _store.SearchHistory(request, linked.Token), linked.Token);
    }

    internal HistorySegmentRead ReadHistorySegment(HistorySegmentKey key, int start = 0, int? maxLength = null)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.ContainsKey(key.Location.ConversationId))
                    throw new InvalidDataException("原对话已删除或不可访问，无法读取原文。");
            }
            return _store.ReadHistorySegment(key, start, maxLength);
        }
    }

    internal ExportPreview PreviewExport(Guid conversationId)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.ContainsKey(conversationId))
                    throw new InvalidDataException("原对话已删除或不可访问，无法导出。");
            }
            return _store.PreviewExport(conversationId);
        }
    }

    internal ExportDocument ExportConversation(Guid conversationId, ExportFormat format)
    {
        lock (_history)
        {
            string workspaceLabel;
            lock (_gate)
            {
                if (!_threads.TryGetValue(conversationId, out var current))
                    throw new InvalidDataException("原对话已删除或不可访问，无法导出。");
                workspaceLabel = Options.Workspaces.Find(current.Summary.Project)?.Name ?? current.Summary.Project;
            }
            return _store.ExportConversation(conversationId, format, workspaceLabel);
        }
    }

    internal async Task<TurnResult> AskAsideAsync(Guid? conversation, Guid? expected, ProviderChoice choice,
        string question, string? effort, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellation);
        TurnRecord[] recent;
        lock (_history)
        {
            var history = conversation is { } id ? Read(id, 3) : [];
            if (history.LastOrDefault()?.TurnId != expected || conversation.HasValue != expected.HasValue)
                throw new InvalidDataException("对话已更新，请核对临时问题。");
            recent = conversation is { } source ? [.. _store.AsideHistory(source, history.Reverse())] : [];
        }
        return await SideQuestion.AskAsync(Providers, _http, choice, question, recent, effort, linked.Token);
    }

    internal Guid Fork(TurnLocation location)
    {
        TurnRecord branch;
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(location.ConversationId, out var source) || source.Busy)
                    throw new InvalidDataException("请等原对话结束后再创建分支。");
            }
            branch = _store.Fork(location);
            lock (_gate)
                _threads.Add(branch.ConversationId, new(Describe(branch)));
        }
        Updates.Signal();
        return branch.ConversationId;
    }

    internal void DeleteRecording(Guid conversation, Guid turn)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(conversation, out var current) || current.Busy)
                    throw new InvalidDataException("请等本轮结束后再删除录制。");
                _store.DeleteRecording(conversation, turn);
                _threads[conversation] = new(current.Summary with { Revision = current.Summary.Revision + 1 });
            }
        }
        Updates.Signal();
    }

    private long _memoryVersion;
    internal long MemoryVersion => Interlocked.Read(ref _memoryVersion);

    internal void Remember(TurnLocation source, MemoryScope scope, string text)
    {
        lock (_history)
            _store.Remember(source, scope, text);
        MemoriesChanged();
    }

    internal async Task<SavedMemory> RememberAsync(TurnRecord source, MemoryScope scope, string text,
        MemoryKind kind, IReadOnlyList<string> paths, CancellationToken token)
    {
        var (liveTarget, workspace) = await ResolveLiveWorkspaceAsync(source.Target, token);
        var stamps = kind == MemoryKind.Fact
            ? await MemoryEvaluator.CaptureStampsAsync(workspace, paths, token)
            : [];
        SavedMemory saved;
        lock (_history)
            saved = _store.Remember(source.Location, scope, text, kind, paths, stamps, liveTarget.Branch, liveTarget.Commit);
        MemoriesChanged();
        return saved;
    }

    internal async Task<SavedMemory> UpdateMemoryAsync(Guid conversation, Guid note, MemoryUpdate update,
        WorkspaceBinding target, CancellationToken token)
    {
        var resolved = update;
        if (update.RefreshVerification || (update.Paths.HasValue && update.Kind != MemoryKind.Preference))
        {
            var (liveTarget, workspace) = await ResolveLiveWorkspaceAsync(target, token);
            var targetPaths = update.Paths;
            if (!targetPaths.HasValue)
            {
                lock (_history)
                    targetPaths = _store.NotesForDeletion(conversation).FirstOrDefault(n => n.Id == note)?.Paths;
            }
            var nextKind = update.Kind;
            if (!nextKind.HasValue)
            {
                lock (_history)
                    nextKind = _store.NotesForDeletion(conversation).FirstOrDefault(n => n.Id == note)?.Kind;
            }
            var stamps = nextKind == MemoryKind.Preference
                ? []
                : await MemoryEvaluator.CaptureStampsAsync(workspace, targetPaths, token);
            resolved = update with
            {
                FileStamps = stamps,
                Branch = liveTarget.Branch,
                Commit = liveTarget.Commit
            };
        }
        SavedMemory updated;
        lock (_history)
            updated = _store.UpdateMemory(conversation, note, resolved);
        MemoriesChanged();
        return updated;
    }

    internal async Task<ImmutableArray<MemoryAssessment>> EvaluateMemoriesAsync(
        Guid? conversation, WorkspaceBinding target, Action? skipped, CancellationToken token)
    {
        SavedMemory[] notes;
        lock (_history)
            notes = _store.Memories(conversation, target, skipped);
        var (liveTarget, workspace) = await ResolveLiveWorkspaceAsync(target, token);
        return await MemoryEvaluator.EvaluateAllAsync(notes, liveTarget, workspace, token);
    }

    private async Task<(WorkspaceBinding Target, ProjectWorkspace? Workspace)> ResolveLiveWorkspaceAsync(
        WorkspaceBinding saved, CancellationToken token)
    {
        var checkout = Options.Workspaces.Find(saved.ProjectId);
        if (checkout?.Slot is null || checkout.Identity != saved.DirectoryId)
            return (saved, null);
        var workspace = checkout.Slot.Workspace;
        try
        {
            var head = await workspace.CurrentHeadAsync(token);
            if (head is null)
                return (saved with { Branch = null, Commit = null }, workspace);
            var live = head.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? saved with { Branch = head[11..] }
                : saved with { Branch = null, Commit = head };
            return (live, workspace);
        }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (saved, null);
        }
    }

    internal void ForgetMemory(Guid conversation, Guid note)
    {
        lock (_history)
            _store.Forget(conversation, note);
        MemoriesChanged();
    }

    private void MemoriesChanged()
    {
        Interlocked.Increment(ref _memoryVersion);
        Updates.Signal();
    }

    internal void Delete(ConversationSummary expected, ReadOnlySpan<SavedMemory> notes = default)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(expected.Id, out var current) || current.Busy || current.Summary.LastTurn != expected.LastTurn)
                    throw new InvalidDataException("对话正在运行或已更新，请重新确认。");
                if (current.Summary.MetadataVersion != expected.MetadataVersion)
                    throw new InvalidDataException("对话名称或状态已更改，请重新确认删除。");
                if (Jobs.HasActive(expected.Id))
                    throw new InvalidDataException("后台任务仍在运行，请先停止任务或等待完成。");
                _store.Delete(expected.Id, expected.LastTurn, notes, expected.MetadataVersion);
                _threads.Remove(expected.Id);
            }
            MemoriesChanged();
            Jobs.Delete(expected.Id);
        }
    }

    internal bool Interrupt(Guid conversation, Guid expected, string? instruction)
    {
        lock (_gate)
        {
            if (_threads.GetValueOrDefault(conversation)?.Owner is not { } run || run.Cancelling)
                return false;
            if (instruction is not null)
            {
                if (SideQuestion.Parse(instruction) is not null || !run.Turn.Steer(expected, instruction))
                    return false;
            }
            else
            {
                if (!run.Turn.Cancel(expected))
                    return false;
                run.Cancelling = true;
            }
        }
        Updates.Signal();
        return true;
    }

    internal bool FinishEarly(Guid conversation, Guid expected)
    {
        lock (_gate)
        {
            if (_threads.GetValueOrDefault(conversation)?.Owner is not { } run || !run.Turn.FinishEarly(expected))
                return false;
        }
        Updates.Signal();
        return true;
    }

    internal bool ResolveQuestion(Guid conversation, Guid expected, Guid question, string? answer)
    {
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(conversation, out var entry) || entry.Preparing || entry.Summary.Archived || entry.Summary.LastTurn != expected)
                    return false;
                if (entry.Owner is { } run)
                {
                    if (!run.Turn.ResolveQuestion(expected, question, answer))
                        return false;
                }
                else
                {
                    _store.ResolveQuestion(conversation, expected, question, answer);
                    _threads[conversation] = new(entry.Summary with { Revision = entry.Summary.Revision + 1 });
                }
            }
        }
        Updates.Signal();
        return true;
    }

    internal bool EditQueue(Guid conversation, Guid expected, int version, Guid message, string text, int move)
    {
        lock (_gate)
        {
            if (_threads.GetValueOrDefault(conversation)?.Owner is not { } run ||
                !run.Turn.EditQueue(expected, version, message, text, move))
            {
                return false;
            }
        }
        Updates.Signal();
        return true;
    }

    internal bool Queue(Guid conversation, Guid expected, string prompt)
    {
        lock (_gate)
        {
            if (_threads.GetValueOrDefault(conversation)?.Owner is not { } run || SideQuestion.Parse(prompt) is not null ||
                !run.Turn.Queue(expected, prompt))
            {
                return false;
            }
        }
        Updates.Signal();
        return true;
    }

    internal string? Withdraw(Guid conversation, Guid expected, Guid message)
    {
        string? text;
        lock (_gate)
            text = _threads.GetValueOrDefault(conversation)?.Owner?.Turn.Withdraw(expected, message);
        if (text is not null)
            Updates.Signal();
        return text;
    }

    internal Task<Guid> StartAsync(Submission input)
    {
        return AdmitAsync(input, null);
    }

    private async Task<Guid> AdmitAsync(Submission input, ActiveTurn? predecessor)
    {
        if (string.IsNullOrWhiteSpace(input.Prompt) || input.Prompt.Length > MaxPromptCharacters ||
            input.ConversationId.HasValue != input.ExpectedTurn.HasValue)
        {
            throw new InvalidDataException("请检查消息长度和当前对话。");
        }
        var token = _shutdown.Token;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Entry? previous = null;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (input.ConversationId is { } id)
            {
                if (!_threads.TryGetValue(id, out previous) || previous.Preparing || previous.Owner != predecessor ||
                    previous.Summary.LastTurn != input.ExpectedTurn || previous.Summary.Project != input.Project)
                {
                    throw new InvalidDataException("对话正在准备或已更新，请核对最新一轮。");
                }
                if (previous.Summary.Archived)
                    throw new InvalidDataException("这段对话已归档，请先恢复后再继续发送。");
                previous.Preparing = true;
            }
            _preparing.Add(ready.Task);
        }
        // A reservation belongs to one thread. No registry or desk lock spans model setup, Git or file reads.
        try
        {
            var workspace = Options.Workspaces.Find(input.Project);
            if (workspace?.Slot is null || input.ConversationId is null && !workspace.Recent ||
                input.Selection is { } expected && (workspace.Identity != expected.Identity || workspace.Head != expected.Head))
            {
                throw new InvalidDataException("工作区已移除、失效或分支已改变，请重新选择。");
            }
            var request = new TurnRequest(input.Prompt, input.Editing, input.Provider, input.ConversationId,
                input.ExpectedTurn, input.Reviewed ? input.ExpectedTurn : null,
                Effort: input.Effort, FromQueue: predecessor is not null, Record: input.Record, Inputs: input.Inputs)
            {
                PreviousReview = previous?.Summary.Review,
                Planning = input.Planning,
                PlanApproval = input.PlanApproval,
                AutoJobContinue = input.AutoJobContinue,
                AutomaticJob = input.AutomaticJob
            };
            var explicitModel = !input.UseRole || request.FromQueue || request.AutomaticJob.HasValue;
            var routes = request.ResolveRoutes(Providers, explicitModel);
            if (input.ExpectedRoutes is { } expectedRoutes && routes != expectedRoutes)
                throw new InvalidDataException("角色模型已变化，请重新核对本轮和摘要的目标提供方。");
            Providers.VerifyHistoryTransfer(previous?.Summary.Model, routes.Primary.Choice, input.AllowHistoryTransfer);
            var provider = await Providers.ConnectRoleAsync(routes, _http, input.Editing, input.AllowHistoryTransfer, token);
            request = request.WithRoutes(routes);

            var lease = await workspace.Slot.AcquireAsync(token);
            IWorkspaceSession? session = null;
            AgentRun? agent = null;
            TurnRecord? published = null;
            try
            {
                session = await lease.Host.OpenAsync(input.Project, "main", cancellationToken: token);
                var head = session.Target.Branch is { } branch ? "refs/heads/" + branch : session.Target.Commit;
                if (session.Target.DirectoryId != workspace.Identity || head != workspace.Head)
                    throw new InvalidDataException("目录或 Git 状态已改变，请重新选择工作区。");
                agent = await AgentRun.CreateAsync(Options.Home, Providers, session, request, provider, token,
                    (turn, filter) => _bindJobs(turn, filter, lease), turn => published = turn, _gitReport, webHttp: _http);
                if (await workspace.Slot.Workspace.CurrentHeadAsync(token) != workspace.Head)
                    throw new InvalidDataException("准备期间 Git 分支已改变，请重新选择工作区。");
                var entry = Describe(agent.Turn.Snapshot, previous?.Summary);
                var run = new ActiveTurn(agent, request.Provider, workspace);
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    var current = Options.Workspaces.Find(input.Project);
                    if (current?.Slot != workspace.Slot || current.Head != workspace.Head ||
                        previous is null && !current.Recent || _threads.GetValueOrDefault(entry.Id) != previous)
                    {
                        throw new InvalidDataException("准备期间工作区或对话已更新，请重新核对。");
                    }
                    _threads[entry.Id] = new(entry, run);
                    run.Completion = ExecuteAsync(entry.Id, run, session, lease);
                }
                Updates.Signal();
                return entry.Id;
            }
            catch
            {
                if (agent is not null)
                {
                    try { published = agent.AbortAdmission(); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
                    agent.Dispose();
                }
                try
                {
                    await using (lease)
                    {
                        if (session is not null)
                            await session.DisposeAsync();
                    }
                }
                finally
                {
                    if (published is not null)
                        RecoverAdmission(published);
                }
                throw;
            }
        }
        finally
        {
            lock (_gate)
            {
                previous?.Preparing = false;
                _preparing.Remove(ready.Task);
            }
            ready.SetResult();
        }
    }

    private void RecoverAdmission(TurnRecord record)
    {
        // Begin already advanced the durable sequence. Always recover Web from the final persisted snapshot.
        var id = record.ConversationId;
        lock (_history)
        {
            var durable = record;
            try { durable = _store.At(id, record.Sequence); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { }
            lock (_gate)
            {
                var previous = _threads.GetValueOrDefault(id)?.Summary;
                var summary = Describe(durable, previous);
                _threads[id] = new(summary with
                {
                    Error = "初始化未完成，请检查配置后重新发送。",
                    Revision = summary.Revision + 1
                });
            }
        }
        Updates.Signal();
    }

    private async Task ExecuteAsync(Guid id, ActiveTurn run, IWorkspaceSession session, WorkspaceSlot.Lease lease)
    {
        // Leave the submitting circuit's synchronization context before starting the model stream.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        string? failure = null;
        try
        {
            await using (lease)
            await using (session)
            {
                await run.Agent.RunAsync(_shutdown.Token, Progress, StopReason.HostShutdown, activity =>
                {
                    lock (_gate)
                        run.Activity = activity;
                    Updates.Signal();
                });
            }
        }
        catch (Exception error)
        {
            _log.LogWarning("Turn {Turn} stopped ({Error})", run.Turn.Snapshot.TurnId, error.GetType().Name);
            failure = "本轮意外中断。请核对已保存的工具结果和工作区。";
        }
        finally
        {
            run.Agent.Dispose();
        }

        // Keep the slot occupied until the successor replaces it. Only this live owner can start
        // the follow-up. Reopening history (including after a crash) never replays a queued prompt.
        var saved = run.Turn.Snapshot;
        if (failure is null && saved.Result.Status == TurnStatus.Completed && !saved.NeedsReview &&
            !saved.FollowUps.IsEmpty && !run.Cancelling && !_shutdown.IsCancellationRequested &&
            !(saved.Editing && saved.Plan is { Status: not PlanStatus.Cleared }))
        {
            try
            {
                var prompt = string.Join("\n\n", saved.FollowUps.Select(m => m.Text));
                var provider = Providers.ForFollowUp(run.Provider);
                await AdmitAsync(new(prompt, saved.Target.ProjectId, provider, saved.Editing,
                    id, saved.TurnId, false, Selection: run.Workspace,
                    Inputs: saved.Review is { } review && ContextCheckpoint.Focus(prompt) is null ? new() { Review = review.Target } : null,
                    Planning: saved.Planning && ContextCheckpoint.Focus(prompt) is null), run);
                return;
            }
            catch (Exception error)
            {
                _log.LogWarning("Follow-up to {Turn} stopped ({Error})", saved.TurnId, error.GetType().Name);
                failure = "下一轮未能启动，请核对工作区和模型设置。";
            }
        }
        lock (_gate)
        {
            if (!_threads.TryGetValue(id, out var entry) || entry.Owner != run)
                return;
            _threads[id] = new(entry.Summary with { Error = failure }, autoProvider: saved.AutoJobContinue ? run.Provider : null,
                autoWorkspace: saved.AutoJobContinue ? run.Workspace : null);
        }
        Updates.Signal();

        void Progress(int _, string? fragment)
        {
            lock (_gate)
                run.Progress(fragment);
            if (fragment is null)
            {
                foreach (var question in run.Turn.Snapshot.Questions.Where(q => q.Pending))
                    Updates.Notice(question.Id, "需要用户答复");
            }
            Updates.Signal();
        }
    }

    private void JobFinished(JobRecord job)
    {
        Updates.Notice(job.JobId, "后台任务已结束");
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested)
                return;
            _jobFollowUps.RemoveWhere(t => t.IsCompleted);
            // Track the task before shutdown can snapshot it, without entering _history on this stack.
            _jobFollowUps.Add(Task.Run(() => ContinueJobAsync(job)));
        }
    }

    private async Task ContinueJobAsync(JobRecord job)
    {
        var completion = new BackgroundCompletion(job.JobId, job.OperationId, job.TurnId, job.Outcome!, job.Cleanup, job.ExitCode);
        try
        {
            ActiveTurn? owner;
            lock (_gate)
            {
                if (_shutdown.IsCancellationRequested || !_threads.TryGetValue(job.ConversationId, out var entry) ||
                    entry.Summary.LastTurn != job.TurnId || entry.Summary.Archived)
                {
                    return;
                }
                owner = entry.Owner;
                if (owner is not null)
                {
                    var live = owner.Turn.Snapshot;
                    if (!live.AutoJobContinue || live.Target != job.Target)
                        return;
                    owner.Turn.RecordJobCompletion(job.TurnId, completion);
                }
            }
            Updates.Signal();
            if (owner is not null)
                await owner.Completion;

            ProviderChoice? provider;
            Checkout? workspace;
            TurnRecord latest;
            lock (_history)
            {
                lock (_gate)
                {
                    if (_shutdown.IsCancellationRequested || !_threads.TryGetValue(job.ConversationId, out var entry) || entry.Busy ||
                        entry.Summary.LastTurn != job.TurnId || entry.Summary.Archived)
                    {
                        return;
                    }
                    latest = _store.Recent(job.ConversationId).First();
                    if (!latest.AutoJobContinue || latest.Target != job.Target || latest.TurnId != job.TurnId)
                        return;
                    latest = _store.RecordJobCompletion(job.ConversationId, job.TurnId, completion);
                    provider = entry.AutoProvider;
                    workspace = entry.AutoWorkspace;
                    _threads[job.ConversationId] = new(entry.Summary with { Revision = entry.Summary.Revision + 1 },
                        autoProvider: provider, autoWorkspace: workspace);
                }
            }
            Updates.Signal();
            if (provider is null || workspace is null || latest.Result.Status != TurnStatus.Completed || latest.NeedsReview ||
                latest.Result.Evidence?.AnswerOnly == AnswerReason.User || latest.Plan is { Status: not PlanStatus.Cleared } ||
                !latest.FollowUps.IsEmpty || latest.Questions.Any(q => q.Pending || q.DeliveredRequest is null) ||
                latest.RequestLimit - latest.Result.RequestNumber < 2 || job.Outcome != "Completed" || job.Cleanup != "Complete" ||
                !latest.JobEvents.Any(e => e.JobId == job.JobId && e.DeliveredRequest is null))
            {
                return;
            }
            var choice = Providers.ForFollowUp(provider);
            await AdmitAsync(new($"后台作业 {job.JobId} 已结束。只读核对该作业的回执与验证结果，报告阻塞项；不要重新运行命令。",
                job.Target.ProjectId, choice, false, job.ConversationId, job.TurnId, false, Selection: workspace,
                AutomaticJob: job.JobId), null);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException or
            System.Text.Json.JsonException or WorkspaceException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            _log.LogDebug("Automatic continuation for {Job} not admitted ({Error})", job.JobId, error.GetType().Name);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Providers.Changed -= Updates.Signal;
        await _shutdown.CancelAsync();
        await _registry.WaitAsync();
        // Pending admissions own sessions and may still publish a running turn or repair a failed Begin.
        Task[] preparing;
        lock (_gate)
            preparing = [.. _preparing];
        await Task.WhenAll(preparing);
        Task[] running;
        lock (_gate)
            running = [.. _threads.Values.Select(entry => entry.Owner?.Completion).OfType<Task>()];
        await Task.WhenAll(running);
        await Jobs.DrainAsync();
        Jobs.Finished -= JobFinished;
        Task[] jobFollowUps;
        lock (_gate)
            jobFollowUps = [.. _jobFollowUps];
        await Task.WhenAll(jobFollowUps);
        _http.Dispose();
        _registry.Dispose();
        _shutdown.Dispose();
    }
}
