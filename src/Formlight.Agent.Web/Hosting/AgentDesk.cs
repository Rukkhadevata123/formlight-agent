using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Web.Hosting.Jobs;

namespace Formlight.Agent.Web.Hosting;

/// <summary>Sidebar item without tool payloads.</summary>
public sealed record ConversationSummary(Guid Id, Guid LastTurn, string Title, string Project, DateTimeOffset Updated,
    string? Model, bool Active, string? Error = null, int Revision = 0);

/// <summary>Current turn with transient model text.</summary>
public sealed record ActiveView(TurnRecord Turn, string Draft, bool Cancelling, bool CanSteer,
    bool FinishRequested, RequestActivity? Activity)
{
    internal string Stage => Activity?.Phase switch
    {
        _ when Cancelling => "正在停止",
        RequestPhase.Writing when Turn.Result.Diagnostics?.Requests.LastOrDefault()?.Input?.Compaction is not null
            => "正在压缩上下文",
        var phase => Label(phase)
    };

    internal string? BudgetHint
    {
        get
        {
            if (Cancelling || Activity is not { } stage)
                return null;
            if (FinishRequested)
            {
                return stage.Phase switch
                {
                    RequestPhase.Executing => "当前工具完成后总结",
                    RequestPhase.Waiting or RequestPhase.Reasoning or RequestPhase.Arguments => "等当前响应结束后收尾",
                    _ => "已请求收尾，不再启动新工具"
                };
            }
            if (!CanSteer)
                return "本次只做总结";
            var left = stage.Limit - stage.Number;
            return left <= 3 ? $"剩余 {left} 次请求，含总结" : null;
        }
    }

    internal static string Label(RequestPhase? phase)
    {
        return phase switch
        {
            RequestPhase.Waiting => "等待模型",
            RequestPhase.Reasoning => "模型推理中",
            RequestPhase.Writing => "正在回答",
            RequestPhase.Arguments => "接收工具参数",
            RequestPhase.Draining => "等待响应流关闭",
            RequestPhase.Validating => "校验响应",
            RequestPhase.Executing => "执行工具",
            RequestPhase.Saving => "保存检查点",
            RequestPhase.Cancelling => "等待取消清理",
            _ => "准备输入"
        };
    }
}

internal sealed record Submission(string Prompt, string Project, ProviderChoice Provider, bool Editing, Guid? ConversationId,
    Guid? ExpectedTurn, bool Reviewed, string? Effort = null, Checkout? Selection = null, bool Record = false, TurnInputs? Inputs = null);

// One host owns the workspaces and running turns. Blazor circuits own only their subscriptions.
internal sealed class AgentDesk : IAsyncDisposable
{
    // Bound a single paste independently of the token budget for the complete model request.
    internal const int MaxPromptCharacters = 1024 * 1024;

    private readonly Lock _gate = new();
    // Readers must not race a directory rename. Always acquire this before _gate when both are needed.
    private readonly Lock _history = new();
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly Dictionary<Guid, ConversationSummary> _threads = [];
    private readonly Dictionary<string, List<ConversationSummary>> _unregistered = [];
    private readonly Dictionary<Guid, Running> _active = [];
    private readonly ConversationStore _store;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _shutdown;
    private readonly ILogger<AgentDesk> _log;
    private readonly Func<TurnRecord, OutputRedactor, WorkspaceSlot.Lease, JobTools?> _bindJobs;

    internal WebOptions Options { get; }
    internal ProviderCatalog Providers { get; }

    internal Task<ModelDirectory> RefreshModelsAsync(ProviderChoice provider)
    {
        return Providers.RefreshAsync(provider, _http, _shutdown.Token);
    }
    internal DeskUpdates Updates { get; } = new();
    internal BackgroundJobs Jobs { get; }

    internal AgentDesk(WebOptions options, HttpMessageHandler handler, IHostApplicationLifetime lifetime, ILogger<AgentDesk> log,
        Func<TurnRecord, OutputRedactor, WorkspaceSlot.Lease, JobTools?>? bindJobs = null)
    {
        Options = options;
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
                _threads.Add(item.ConversationId, Describe(item, false));
            }
            else
            {
                if (!_unregistered.TryGetValue(identity, out var pending))
                    _unregistered.Add(identity, pending = []);
                pending.Add(Describe(item, false));
            }
        }
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromDays(1) };
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        Jobs = new(options.Conversations, Updates, _shutdown.Token, _log);
        _bindJobs = bindJobs ?? Jobs.Bind;
    }

    internal async Task<Checkout> RegisterAsync(Checkout preview, CancellationToken token)
    {
        await _admission.WaitAsync(token);
        try
        {
            // Reopening a directory used with --root can reuse its original binding, never another directory's ID.
            _unregistered.TryGetValue(preview.Identity, out var pending);
            var existing = pending?.FirstOrDefault(t => Options.Workspaces.Find(t.Project) is null);
            if (existing is not null && Options.Workspaces.Find(preview.Id) is null)
                preview = preview with { Id = existing.Project };
            var selected = await Options.Workspaces.RegisterAsync(preview, token);
            if (pending is not null)
            {
                lock (_gate)
                {
                    foreach (var item in pending.Where(t => t.Project == selected.Id))
                        _threads.TryAdd(item.Id, item);
                }
                _unregistered.Remove(preview.Identity);
            }
            Updates.Signal();
            return selected;
        }
        finally { _admission.Release(); }
    }

    internal async Task ForgetAsync(string project, CancellationToken token)
    {
        await _admission.WaitAsync(token);
        try
        {
            Options.Workspaces.Forget(project);
            Updates.Signal();
        }
        finally { _admission.Release(); }
    }

    private ConversationSummary Describe(TurnRecord record, bool active)
    {
        var prompt = record.Prompt.Trim();
        if (ContextCheckpoint.Focus(prompt) is not null)
        {
            prompt = _store.Recent(record.ConversationId).Skip(1)
                .FirstOrDefault(r => ContextCheckpoint.Focus(r.Prompt) is null)?.Prompt.Trim() ?? prompt;
        }
        var title = prompt.Length > 80 ? prompt[..(char.IsHighSurrogate(prompt[79]) ? 79 : 80)] + "…" : prompt;
        if (record.Inherited is not null)
            title = $"分支 · {title}";
        return new(record.ConversationId, record.TurnId, title, record.Target.ProjectId, record.StartedAt, record.Model, active);
    }

    internal ConversationSummary[] Threads()
    {
        lock (_gate)
            return [.. _threads.Values.OrderByDescending(t => t.Updated)];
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
        {
            return _active.TryGetValue(id, out var run)
                ? new(run.Turn.Snapshot, run.Draft.ToString(), run.Cancelling, run.Turn.CanSteer,
                    run.Turn.FinishRequested, run.Activity) : null;
        }
    }

    internal async Task<TurnResult> AskAsideAsync(Guid? conversation, Guid? expected, ProviderChoice choice,
        string question, string? effort, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, cancellation);
        var history = conversation is { } id ? Read(id, 3) : [];
        return history.LastOrDefault()?.TurnId == expected && conversation.HasValue == expected.HasValue
            ? await SideQuestion.AskAsync(Providers, _http, choice, question, history.Reverse(), effort, linked.Token)
            : throw new InvalidDataException("对话已更新，请核对临时问题。");
    }

    internal Guid Fork(TurnLocation location)
    {
        TurnRecord branch;
        lock (_history)
        {
            lock (_gate)
            {
                if (!_threads.TryGetValue(location.ConversationId, out var source) || source.Active)
                    throw new InvalidDataException("请等原对话结束后再创建分支。");
            }
            branch = _store.Fork(location);
            lock (_gate)
                _threads.Add(branch.ConversationId, Describe(branch, false));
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
                if (!_threads.TryGetValue(conversation, out var current) || current.Active)
                    throw new InvalidDataException("请等本轮结束后再删除录制。");
                _store.DeleteRecording(conversation, turn);
                _threads[conversation] = current with { Revision = current.Revision + 1 };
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
                if (!_threads.TryGetValue(expected.Id, out var current) || current.Active || current.LastTurn != expected.LastTurn)
                    throw new InvalidDataException("对话正在运行或已更新，请重新确认。");
                if (Jobs.HasActive(current.Id))
                    throw new InvalidDataException("后台任务仍在运行，请先停止任务或等待完成。");
                _store.Delete(current.Id, current.LastTurn, notes);
                _threads.Remove(current.Id);
            }
            MemoriesChanged();
            Jobs.Delete(expected.Id);
        }
    }

    internal bool Interrupt(Guid conversation, Guid expected, string? instruction)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(conversation, out var run) || run.Cancelling)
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
            if (!_active.TryGetValue(conversation, out var run) || !run.Turn.FinishEarly(expected))
                return false;
        }
        Updates.Signal();
        return true;
    }

    internal bool Queue(Guid conversation, Guid expected, string prompt)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(conversation, out var run) || SideQuestion.Parse(prompt) is not null ||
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
            text = _active.GetValueOrDefault(conversation)?.Turn.Withdraw(expected, message);
        if (text is not null)
            Updates.Signal();
        return text;
    }

    internal Task<Guid> StartAsync(Submission input)
    {
        return AdmitAsync(input, null);
    }

    private async Task<Guid> AdmitAsync(Submission input, Running? predecessor)
    {
        if (string.IsNullOrWhiteSpace(input.Prompt) || input.Prompt.Length > MaxPromptCharacters ||
            input.ConversationId.HasValue != input.ExpectedTurn.HasValue)
        {
            throw new InvalidDataException("请检查消息长度和当前对话。");
        }
        var token = _shutdown.Token;
        await _admission.WaitAsync(token);
        try
        {
            lock (_gate)
            {
                if (input.ConversationId is { } id && (!_threads.TryGetValue(id, out var previous) ||
                    previous.LastTurn != input.ExpectedTurn || previous.Project != input.Project ||
                    _active.GetValueOrDefault(id) != predecessor))
                {
                    throw new InvalidDataException("对话已更新，请核对最新一轮。");
                }
            }
            var workspace = Options.Workspaces.Find(input.Project);
            if (workspace?.Slot is null || input.ConversationId is null && !workspace.Recent ||
                input.Selection is { } expected && (workspace.Identity != expected.Identity || workspace.Head != expected.Head))
            {
                throw new InvalidDataException("工作区已移除、失效或分支已改变，请重新选择。");
            }
            var provider = await Providers.ConnectAsync(input.Provider, _http, input.Editing, token, input.Effort);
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
                var request = new TurnRequest(input.Prompt, input.Editing, input.Provider, input.ConversationId,
                    input.ExpectedTurn, input.Reviewed ? input.ExpectedTurn : null,
                    Effort: input.Effort, FromQueue: predecessor is not null, Record: input.Record, Inputs: input.Inputs);
                agent = await AgentRun.CreateAsync(Options.Home, Providers, session, request, provider, token,
                    (turn, filter) => _bindJobs(turn, filter, lease), turn => published = turn);
                var entry = Describe(agent.Turn.Snapshot, true);
                var run = new Running(agent, input.Provider, workspace);
                lock (_gate)
                {
                    _active[entry.Id] = run;
                    _threads[entry.Id] = entry;
                    run.Completion = ExecuteAsync(entry.Id, run, session, lease);
                }
                Updates.Signal();
                return entry.Id;
            }
            catch
            {
                agent?.Dispose();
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
                        RecoverAdmission(published, predecessor);
                }
                throw;
            }
        }
        finally
        {
            _admission.Release();
        }
    }

    private void RecoverAdmission(TurnRecord record, Running? predecessor)
    {
        // Begin already advanced the durable sequence. Even a queued successor can fail before RunAsync.
        var id = record.ConversationId;
        lock (_history)
        {
            lock (_gate)
            {
                if (predecessor is not null)
                    _active.Remove(id);
                _threads[id] = Describe(record, false) with { Error = "初始化未完成，请检查配置后重新发送。" };
            }
        }
        Updates.Signal();
    }

    private async Task ExecuteAsync(Guid id, Running run, IWorkspaceSession session, WorkspaceSlot.Lease lease)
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
            !saved.FollowUps.IsEmpty && !run.Cancelling && !_shutdown.IsCancellationRequested)
        {
            try
            {
                var prompt = string.Join("\n\n", saved.FollowUps.Select(m => m.Text));
                await AdmitAsync(new(prompt, saved.Target.ProjectId, run.Provider, saved.Editing,
                    id, saved.TurnId, false, Selection: run.Workspace), run);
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
            if (_active.GetValueOrDefault(id) != run)
                return;
            _active.Remove(id);
            _threads[id] = _threads[id] with { Active = false, Error = failure };
        }
        Updates.Signal();

        void Progress(int _, string? fragment)
        {
            lock (_gate)
            {
                if (fragment is null)
                    run.Draft.Clear();
                else
                    run.Draft.Append(fragment);
            }
            Updates.Signal();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Providers.Changed -= Updates.Signal;
        await _shutdown.CancelAsync();
        await _admission.WaitAsync();
        Task[] running;
        lock (_gate)
            running = [.. _active.Values.Select(run => run.Completion)];
        await Task.WhenAll(running);
        await Jobs.DrainAsync();
        _http.Dispose();
        _admission.Dispose();
        _shutdown.Dispose();
    }

    private sealed class Running(AgentRun agent, ProviderChoice provider, Checkout workspace)
    {
        internal AgentRun Agent => agent;
        internal ProviderChoice Provider => provider;
        internal Checkout Workspace => workspace;
        internal ConversationTurn Turn => agent.Turn;
        internal StringBuilder Draft { get; } = new();
        internal Task Completion { get; set; } = Task.CompletedTask;
        internal bool Cancelling { get; set; }
        internal RequestActivity? Activity { get; set; }
    }
}
