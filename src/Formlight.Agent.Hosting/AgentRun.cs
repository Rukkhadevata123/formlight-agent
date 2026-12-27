using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Hosting.Git;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting;

/// <summary>A model selection and the exact conversation revision admitted by the caller.</summary>
public sealed record TurnRequest(string Prompt, bool Editing, ProviderChoice Provider, Guid? ConversationId,
    Guid? ExpectedTurn, Guid? ReviewedTurn, bool ConfirmWorkspace = false, string? Effort = null, bool FromQueue = false,
    bool Record = false, TurnInputs? Inputs = null)
{
    /// <summary>Selector from the expected predecessor. Always resolve revisions and evidence again.</summary>
    public ReviewTarget? PreviousReview { get; init; }
    /// <summary>Read-only investigation without execution grants.</summary>
    public bool Planning { get; init; }
    /// <summary>Explicit user confirmation of the current goal version.</summary>
    public Guid? PlanApproval { get; init; }
    /// <summary>User opt-in for background completion events in this editing turn.</summary>
    public bool AutoJobContinue { get; init; }
    /// <summary>Host-only bounded read-only successor for a verified job completion.</summary>
    public Guid? AutomaticJob { get; init; }
    /// <summary>Origin of the admitted model selection.</summary>
    public string ModelSource { get; init; } = "turn";
    /// <summary>Frozen role-specific effort source, when selected.</summary>
    public string? EffortSource { get; init; }
    /// <summary>Configured independent summary route for diagnostics.</summary>
    public RoleSelection? SummaryRole { get; init; }

    // A bare continuation can inherit the comparison, never the previous evidence or editing grants.
    internal ReviewTarget? EffectiveReview => Inputs?.Review ??
        (!Editing && !Planning && ExpectedTurn.HasValue && ConversationContext.IsContinuation(Prompt) ? PreviousReview : null);

    /// <summary>Choose the primary role independently of the tools granted by the host.</summary>
    public static string ModelRole(bool reviewing, bool planning)
    {
        return reviewing ? "review" : planning ? "plan" : "ordinary";
    }

    /// <summary>Resolve the requested destinations against the same comparison used at admission.</summary>
    public RoleRoutes ResolveRoutes(ProviderCatalog providers, bool explicitModel)
    {
        return providers.ResolveRoutes(ModelRole(EffectiveReview is not null, Planning), Provider, Effort, explicitModel);
    }

    /// <summary>Bind the connected model and its diagnostic sources together.</summary>
    public TurnRequest WithRoutes(RoleRoutes routes)
    {
        return this with
        {
            Provider = routes.Primary.Choice,
            Effort = routes.Primary.Effort,
            ModelSource = routes.Primary.Source,
            EffortSource = routes.Primary.EffortSource,
            SummaryRole = routes.Summary
        };
    }
}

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
        Func<TurnRecord, OutputRedactor, JobTools?>? bindJobs = null, Action<TurnRecord>? published = null,
        GitReport? gitReport = null, HttpClient? webHttp = null)
    {
        token.ThrowIfCancellationRequested();
        if (SideQuestion.Parse(request.Prompt) is not null)
            throw new InvalidDataException("临时追问应单独发送。");
        var selection = request.EffectiveReview;
        var compact = ContextCheckpoint.Focus(request.Prompt) is not null;
        WebTools? web = null;
        if (request.Inputs?.WebProvider is { } search)
        {
            if (compact || request.Planning || request.FromQueue || webHttp is null)
                throw new InvalidDataException("请在本轮消息中单独启用联网。");
            var client = await providers.OpenWebAsync(search, webHttp, provider.Redact, token);
            web = new WebTools(client, request.Prompt);
        }
        if (selection is not null && (request.Editing || request.Planning || compact))
            throw new InvalidDataException("请单独发送审查请求。");
        var git = session.LocalWorkspace is { } workspace && session.Target.RepositoryId is not null
            ? new LocalGit(workspace, gitReport ?? GitWorktree.ReportAsync) : null;
        var review = selection is null ? null : await GitReview.PrepareAsync(git, session, selection,
            provider.Redact, request.Provider.MaxInputTokens, token);
        var tracker = review is null && !compact && !request.Planning && !request.AutomaticJob.HasValue ? new GitChangeTracker(git, session, provider.Redact) : null;
        if (tracker is not null)
            await tracker.StartAsync(token);
        var attachments = request.Inputs is null ? [] :
            await request.Inputs.ResolveAsync(home.Store, request, session, provider.Redact, token);
        var policy = providers.Harness(session.LocalWorkspace?.Root, session.Target.DirectoryId)
            .Resolve(request.Provider, request.Editing, request.Effort,
                reviewing: selection is not null || request.Planning || request.AutomaticJob.HasValue,
                summaryModel: request.SummaryRole?.Choice);
        policy = policy with { Report = policy.Report.Add(new("model", request.ModelSource, request.Provider.Label)) };
        if (request.EffortSource is { } effortSource)
        {
            policy = policy with { Report = [.. policy.Report.Select(item => item.Name == "reasoningEffort" ? item with { Source = effortSource } : item)] };
        }
        if (request.SummaryRole is { } summaryRole)
        {
            policy = policy with
            {
                Report = policy.Report.Add(new("summaryModel", summaryRole.Source, summaryRole.Choice.Label,
                    $"input {summaryRole.Choice.MaxInputTokens}; output {summaryRole.Choice.MaxOutputTokens}; effort {summaryRole.Choice.ResolveEffort(summaryRole.Effort) ?? "omit"}"))
            };
        }
        if (request.Inputs?.WebProvider is { } webProvider)
            policy = policy with { Report = policy.Report.Add(new("webProvider", "turn", webProvider)) };
        var memory = await TurnInputs.RecallAsync(home.Store, request, session, policy, provider.Redact, token);
        var guidance = new TurnGuidance(providers, session, provider.Redact, policy);
        if (!compact)
        {
            var paths = request.Inputs is { } inputs ? inputs.RulePaths.Concat(inputs.ReferencedPaths) : [];
            await guidance.LoadAsync(token, paths.Concat(review?.Scope.Included ?? []), request.Inputs?.Skills);
        }
        token.ThrowIfCancellationRequested();
        var turn = home.Store.Begin(session.Target, request.Prompt, request.Editing, request.ConversationId, request.ReviewedTurn,
            request.ConfirmWorkspace, request.Provider.Label, request.ExpectedTurn,
            request.Provider.ResolveEffort(request.Effort), request.FromQueue, policy, [.. attachments.Select(a => a.Label)], review?.Scope,
            request.Planning, request.PlanApproval, provider.MaxRequests, request.AutoJobContinue, request.AutomaticJob);
        try
        {
            published?.Invoke(turn.Snapshot);
            token.ThrowIfCancellationRequested();
            var readOnlyGoal = !request.Editing && turn.Snapshot.Plan is { Status: not PlanStatus.Cleared };
            var automatic = request.AutomaticJob.HasValue;
            var jobs = review is null && !request.Planning && !readOnlyGoal ? bindJobs?.Invoke(turn.Snapshot, provider.Redact) : null;
            var tools = WorkspaceTools.Create(session, request.Editing, provider.Redact.Json, jobs, guidance.Reader, review is not null,
                request.Planning || readOnlyGoal || automatic, jobStatusOnly: automatic, openedSkills: guidance.OpenedSkills,
                includeImage: request.Provider.Capabilities.AcceptsImages && !compact);
            if (request.Planning || request.Editing && turn.Snapshot.Plan is { Status: PlanStatus.Active })
                tools = [.. tools, new PlanTool(turn, provider.Redact.Text)];
            if (review is null && !compact)
            {
                tools = [.. tools, .. new HistoryTools(home.Store, turn.Snapshot, provider.Redact).Create()];
                if (!automatic)
                    tools = [.. tools, new AskUserTool(turn, provider.Redact.Text)];
            }
            if (web is not null)
                tools = [.. tools, .. web.Create()];
            var limit = turn.Snapshot.RequestLimit > 0 ? turn.Snapshot.RequestLimit : provider.MaxRequests;
            var loop = new AgentLoop(provider.Model, tools, limit, request.Provider.Timeouts, record: request.Record)
            {
                Guidance = [.. guidance.Items],
                InspectChangesAsync = tracker is null ? null : tracker.FinishAsync,
                Attachments = review is null ? [.. memory, .. attachments] : [.. memory, .. attachments, review.Evidence]
            };
            return new AgentRun(turn, loop);
        }
        catch
        {
            try
            {
                var restored = turn.AbortBeforeStart();
                published?.Invoke(restored);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
            finally { turn.Dispose(); }
            throw;
        }
    }

    /// <summary>The host can inspect, steer or cancel the active turn.</summary>
    public ConversationTurn Turn { get; }

    /// <summary>Undo a known-not-started reservation before disposing a rejected admission.</summary>
    public TurnRecord AbortAdmission()
    {
        return Turn.AbortBeforeStart();
    }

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
