using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using Formlight.Agent.Web.Hosting.Jobs;

namespace Formlight.Agent.Web.Hosting;

/// <summary>Sidebar item without tool payloads.</summary>
public sealed record ConversationSummary(Guid Id, Guid LastTurn, string Title, string Project, DateTimeOffset Updated,
    string? Model, bool Active, string? Error = null);

/// <summary>Current turn with transient model text.</summary>
public sealed record ActiveView(TurnRecord Turn, string Draft, bool Cancelling);

internal sealed record Submission(string Prompt, string Project, string Provider, bool Editing, Guid? ConversationId,
    Guid? ExpectedTurn, bool Reviewed);

// One host owns the workspaces and running turns. Blazor circuits own only their subscriptions.
internal sealed class AgentDesk : IAsyncDisposable
{
    // Bound a single paste independently of the token budget for the complete model request.
    internal const int MaxPromptCharacters = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly Dictionary<Guid, ConversationSummary> _threads = [];
    private readonly Dictionary<Guid, Running> _active = [];
    private readonly ConversationStore _store;
    private readonly LocalWorkspaceHost _host;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _shutdown;
    private readonly ILogger<AgentDesk> _log;

    internal WebOptions Options { get; }
    internal ProviderCatalog Providers { get; }
    internal DeskUpdates Updates { get; } = new();
    internal BackgroundJobs Jobs { get; }

    internal AgentDesk(WebOptions options, HttpMessageHandler handler, IHostApplicationLifetime lifetime, ILogger<AgentDesk> log)
    {
        Options = options;
        _log = log;
        Providers = options.Providers;
        Providers.Changed += Updates.Signal;
        _store = new ConversationStore(options.Conversations);
        foreach (var item in _store.Latest())
        {
            if (options.Checkouts.Any(c => c.Id == item.Target.ProjectId && c.Identity == item.Target.DirectoryId))
                _threads.Add(item.ConversationId, Describe(item, false));
        }
        _host = new LocalWorkspaceHost(options.Catalog);
        _http = new HttpClient(handler);
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        Jobs = new(_host, options.Conversations, Updates, _shutdown.Token, _log);
    }

    private static ConversationSummary Describe(TurnRecord record, bool active)
    {
        var prompt = record.Prompt.Trim();
        var title = prompt.Length > 80 ? prompt[..(char.IsHighSurrogate(prompt[79]) ? 79 : 80)] + "…" : prompt;
        return new(record.ConversationId, record.TurnId, title, record.Target.ProjectId, record.StartedAt, record.Model, active);
    }

    internal ConversationSummary[] Threads()
    {
        lock (_gate)
            return [.. _threads.Values.OrderByDescending(t => t.Updated)];
    }

    internal TurnRecord[] Read(Guid id, int count)
    {
        lock (_gate)
            return _threads.ContainsKey(id) ? [.. _store.Recent(id).Take(count).Reverse()] : [];
    }

    internal ActiveView? Current(Guid id)
    {
        lock (_gate)
        {
            return _active.TryGetValue(id, out var run)
                ? new(run.Turn.Snapshot, run.Draft.ToString(), run.Cancelling) : null;
        }
    }

    internal void Delete(ConversationSummary expected)
    {
        lock (_gate)
        {
            if (!_threads.TryGetValue(expected.Id, out var current) || current.Active || current.LastTurn != expected.LastTurn)
                throw new InvalidDataException("对话正在运行或已更新，请重新确认。");
            if (Jobs.HasActive(current.Id))
                throw new InvalidDataException("后台任务仍在运行，请先停止任务或等待完成。");
            _store.Delete(current.Id, current.LastTurn);
            _threads.Remove(current.Id);
            Jobs.Delete(current.Id);
        }
        Updates.Signal();
    }

    internal bool Interrupt(Guid conversation, Guid expected, string? instruction)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(conversation, out var run) || run.Cancelling)
                return false;
            if (instruction is not null)
            {
                if (!run.Turn.Steer(expected, instruction))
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

    internal async Task<Guid> StartAsync(Submission input)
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
                    previous.LastTurn != input.ExpectedTurn || previous.Project != input.Project || previous.Active))
                {
                    throw new InvalidDataException("对话已更新，请核对最新一轮。");
                }
            }
            var selected = Providers.Choices().SingleOrDefault(p => p.Label == input.Provider)
                ?? throw new InvalidDataException("请重新选择提供方。");
            var (model, redact, maxRequests) = await Providers.ConnectAsync(selected, _http, token);
            var session = await _host.OpenAsync(input.Project, "main", cancellationToken: token);
            ConversationTurn? turn = null;
            try
            {
                turn = _store.Begin(session.Target, input.Prompt, input.Editing, input.ConversationId,
                    input.Reviewed ? input.ExpectedTurn : null, model: input.Provider, expectedLastTurn: input.ExpectedTurn);
                var tools = WorkspaceTools.Create(session, input.Editing, redact.Json, Jobs.Bind(turn.Snapshot, redact));
                var agent = new AgentLoop(model, tools, maxRequests);
                var entry = Describe(turn.Snapshot, true);
                var run = new Running(turn);
                lock (_gate)
                {
                    _active.Add(entry.Id, run);
                    _threads[entry.Id] = entry;
                    run.Completion = ExecuteAsync(entry.Id, run, agent, session);
                }
                Updates.Signal();
                return entry.Id;
            }
            catch
            {
                turn?.Dispose();
                await session.DisposeAsync();
                throw;
            }
        }
        finally
        {
            _admission.Release();
        }
    }

    private async Task ExecuteAsync(Guid id, Running run, AgentLoop agent, IWorkspaceSession session)
    {
        // Leave the submitting circuit's synchronization context before starting the model stream.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        string? failure = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            agent.Progress += (_, fragment) =>
            {
                lock (_gate)
                {
                    if (fragment is null)
                        run.Draft.Clear();
                    else
                        run.Draft.Append(fragment);
                }
                Updates.Signal();
            };
            await using (session)
            {
                var result = await agent.RunAsync(run.Turn, deadline.Token);
                if (result.Status == TurnStatus.Cancelled && deadline.IsCancellationRequested)
                    failure = "请求超时或宿主正在关闭。";
            }
        }
        catch (Exception error)
        {
            _log.LogWarning("Turn {Turn} stopped ({Error})", run.Turn.Snapshot.TurnId, error.GetType().Name);
            failure = "本轮意外中断。请核对已保存的工具结果和工作区。";
        }
        finally
        {
            run.Turn.Dispose();
            lock (_gate)
            {
                _active.Remove(id);
                _threads[id] = _threads[id] with { Active = false, Error = failure };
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
        await _host.DisposeAsync();
        _http.Dispose();
        _admission.Dispose();
        _shutdown.Dispose();
    }

    private sealed class Running(ConversationTurn turn)
    {
        internal ConversationTurn Turn => turn;
        internal StringBuilder Draft { get; } = new();
        internal Task Completion { get; set; } = Task.CompletedTask;
        internal bool Cancelling { get; set; }
    }
}
