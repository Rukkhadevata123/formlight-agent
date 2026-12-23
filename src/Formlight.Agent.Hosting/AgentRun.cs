using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;

namespace Formlight.Agent.Hosting;

/// <summary>A model selection and the exact conversation revision admitted by the caller.</summary>
public sealed record TurnRequest(string Prompt, bool Editing, ProviderChoice Provider, Guid? ConversationId,
    Guid? ExpectedTurn, Guid? ReviewedTurn, bool ConfirmWorkspace = false, string? Effort = null, bool FromQueue = false,
    bool Record = false, TurnInputs? Inputs = null);

/// <summary>Owns the conversation writer for one invocation. The host owns the workspace session and its lifetime.</summary>
public sealed class AgentRun : IDisposable
{
    private readonly AgentLoop _loop;

    private AgentRun(ConversationTurn turn, AgentLoop loop)
    {
        Turn = turn;
        _loop = loop;
    }

    /// <summary>Resolve conventions once against this session, without changing the selected provider or tool grants.</summary>
    public static async Task<AgentRun> CreateAsync(AgentHome home, ProviderCatalog providers, IWorkspaceSession session,
        TurnRequest request, (IModelClient Model, OutputRedactor Redact, int MaxRequests) provider, CancellationToken token,
        Func<TurnRecord, OutputRedactor, JobTools?>? bindJobs = null, Action<TurnRecord>? published = null)
    {
        token.ThrowIfCancellationRequested();
        if (SideQuestion.Parse(request.Prompt) is not null)
            throw new InvalidDataException("临时追问应单独发送。");
        var attachments = request.Inputs is null ? [] :
            await request.Inputs.ResolveAsync(home.Store, request, session, provider.Redact, token);
        var policy = providers.Harness(session.LocalWorkspace?.Root, session.Target.DirectoryId)
            .Resolve(request.Provider, request.Editing, request.Effort);
        var memory = TurnInputs.Recall(home.Store, request, session.Target, provider.Redact, token);
        var turn = home.Store.Begin(session.Target, request.Prompt, request.Editing, request.ConversationId, request.ReviewedTurn,
            request.ConfirmWorkspace, request.Provider.Label, request.ExpectedTurn,
            request.Provider.ResolveEffort(request.Effort), request.FromQueue, policy, [.. attachments.Select(a => a.Label)]);
        try
        {
            published?.Invoke(turn.Snapshot);
            var guidance = new TurnGuidance(providers, session, provider.Redact, policy);
            if (ContextCheckpoint.Focus(request.Prompt) is null)
                await guidance.LoadAsync(token);
            token.ThrowIfCancellationRequested();
            var jobs = bindJobs?.Invoke(turn.Snapshot, provider.Redact);
            var tools = WorkspaceTools.Create(session, request.Editing, provider.Redact.Json, jobs, guidance.Reader);
            var loop = new AgentLoop(provider.Model, tools, provider.MaxRequests, request.Provider.Timeouts, record: request.Record)
            {
                Guidance = [.. guidance.Items],
                Attachments = [.. memory, .. attachments]
            };
            return new AgentRun(turn, loop);
        }
        catch
        {
            turn.Dispose();
            throw;
        }
    }

    /// <summary>The host can inspect, steer or cancel the active turn.</summary>
    public ConversationTurn Turn { get; }

    /// <summary>Run once. Only the Web host supplies a streaming observer.</summary>
    public async Task<TurnResult> RunAsync(CancellationToken token, Action<int, string?>? progress = null,
        StopReason cancellationReason = StopReason.User, Action<RequestActivity>? activity = null)
    {
        _loop.Progress += progress;
        _loop.Activity += activity;
        try { return await _loop.RunAsync(Turn, token, cancellationReason); }
        finally
        {
            _loop.Progress -= progress;
            _loop.Activity -= activity;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Turn.Dispose();
    }
}
