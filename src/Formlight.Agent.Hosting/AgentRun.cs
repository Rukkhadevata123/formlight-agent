using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;

namespace Formlight.Agent.Hosting;

/// <summary>A model selection and the exact conversation revision admitted by the caller.</summary>
public sealed record TurnRequest(string Prompt, bool Editing, string ModelLabel, Guid? ConversationId,
    Guid? ExpectedTurn, Guid? ReviewedTurn, bool ConfirmWorkspace = false, string? ReasoningEffort = null, bool FromQueue = false,
    bool Record = false);

/// <summary>Owns the conversation writer for one invocation. The host owns the workspace session and its lifetime.</summary>
public sealed class AgentRun : IDisposable
{
    private readonly AgentLoop _loop;

    /// <summary>Reserve the turn before binding optional host tools to its identity.</summary>
    public AgentRun(ConversationStore store, IWorkspaceSession session, TurnRequest request,
        (IModelClient Model, OutputRedactor Redact, int MaxRequests) provider,
        Func<TurnRecord, OutputRedactor, JobTools>? bindJobs = null, TimeLimits? timeouts = null)
    {
        Turn = store.Begin(session.Target, request.Prompt, request.Editing, request.ConversationId, request.ReviewedTurn,
            request.ConfirmWorkspace, request.ModelLabel, request.ExpectedTurn, request.ReasoningEffort, request.FromQueue);
        try
        {
            var jobs = bindJobs?.Invoke(Turn.Snapshot, provider.Redact);
            var tools = WorkspaceTools.Create(session, request.Editing, provider.Redact.Json, jobs);
            _loop = new AgentLoop(provider.Model, tools, provider.MaxRequests, timeouts, record: request.Record);
        }
        catch
        {
            Turn.Dispose();
            throw;
        }
    }

    /// <summary>The host can inspect, steer or cancel the active turn.</summary>
    public ConversationTurn Turn { get; }

    /// <summary>Run once. Only the Web host supplies a streaming observer.</summary>
    public async Task<TurnResult> RunAsync(CancellationToken token, Action<int, string?>? progress = null,
        StopReason cancellationReason = StopReason.User)
    {
        _loop.Progress += progress;
        try { return await _loop.RunAsync(Turn, token, cancellationReason); }
        finally { _loop.Progress -= progress; }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Turn.Dispose();
    }
}
