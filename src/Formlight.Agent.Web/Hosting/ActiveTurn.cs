using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;

namespace Formlight.Agent.Web.Hosting;

/// <summary>Sidebar item without tool payloads.</summary>
public sealed record ConversationSummary(Guid Id, Guid LastTurn, string Title, string Project, DateTimeOffset Updated,
    string? Model, bool Active, string? Error = null, int Revision = 0)
{
    internal ReviewTarget? Review { get; init; }

    /// <summary>Prompt-derived fallback summary, kept separate from a user-assigned display name.</summary>
    public string PromptTitle { get; init; } = Title;

    /// <summary>User-assigned display title, or null when using PromptTitle.</summary>
    public string? CustomTitle { get; init; }

    /// <summary>Whether the conversation is pinned above regular active threads.</summary>
    public bool Pinned { get; init; }

    /// <summary>When the conversation was pinned.</summary>
    public DateTimeOffset? PinnedAt { get; init; }

    /// <summary>Whether the conversation is archived out of the active sidebar.</summary>
    public bool Archived { get; init; }

    /// <summary>When the conversation was archived.</summary>
    public DateTimeOffset? ArchivedAt { get; init; }

    /// <summary>Optimistic concurrency version for thread-meta mutations.</summary>
    public int MetadataVersion { get; init; }
    internal System.Collections.Immutable.ImmutableDictionary<int, HistoryChoice> Selection { get; init; } =
        [];
}

/// <summary>Cross-page navigation destination from search hits or previews.</summary>
public sealed record JumpTarget(Guid ConversationId, Guid TurnId, int Sequence, string? CallId = null);

/// <summary>Pre-selected source when opening the quote picker from one turn, tool receipt or search preview.</summary>
public sealed record QuotePreset(Guid ConversationId, int Sequence, QuoteKind Kind, string? CallId = null, int? ReceiptIndex = null);

/// <summary>Current turn with transient model text.</summary>
public sealed record ActiveView(TurnRecord Turn, string Draft, bool Cancelling, bool CanSteer,
    bool FinishRequested, RequestActivity? Activity)
{
    internal bool Inspecting => Activity?.Phase == RequestPhase.InspectingChanges;
    internal bool ControlsClosed => Cancelling || Inspecting;

    internal string Stage => Activity?.Phase switch
    {
        RequestPhase.Cancelling => Label(RequestPhase.Cancelling),
        _ when Cancelling && !Inspecting => "正在停止",
        RequestPhase.RetryWait when Turn.Result.Diagnostics?.Retry is { } wait => $"{RetryReason(wait)} · 等待 {wait.DelaySeconds} 秒后重试",
        RequestPhase.Writing when Turn.Result.Diagnostics?.Requests.LastOrDefault()?.Input?.Compaction is not null
            => "正在压缩上下文",
        var phase => Label(phase)
    };

    internal string? BudgetHint
    {
        get
        {
            if (ControlsClosed || Activity is not { } stage)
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

    internal static string RetryReason(RateLimitWait wait)
    {
        return wait.Kind == "before-send" ? "发送前失败" : "服务限流";
    }

    internal static string Label(RequestPhase? phase)
    {
        return phase switch
        {
            RequestPhase.Waiting => "等待模型首次响应",
            RequestPhase.RetryWait => "等待重试",
            RequestPhase.Reasoning => "模型推理中",
            RequestPhase.Writing => "正在回答",
            RequestPhase.Arguments => "接收工具参数",
            RequestPhase.Draining => "等待响应流关闭",
            RequestPhase.Validating => "校验响应",
            RequestPhase.Executing => "执行工具",
            RequestPhase.Saving => "保存检查点",
            RequestPhase.Cancelling => "等待取消清理",
            RequestPhase.InspectingChanges => "正在核对 Git 变更",
            _ => "准备输入"
        };
    }
}

// Accessed under the desk gate. No draft or provider/session handle enters the sidebar.
internal sealed class ActiveTurn(AgentRun agent, ProviderChoice provider, Checkout workspace)
{
    internal AgentRun Agent => agent;
    internal ProviderChoice Provider => provider;
    internal Checkout Workspace => workspace;
    internal ConversationTurn Turn => agent.Turn;
    private readonly StringBuilder _draft = new();
    internal Task Completion { get; set; } = Task.CompletedTask;
    internal bool Cancelling { get; set; }
    internal RequestActivity? Activity { get; set; }

    internal ActiveView View()
    {
        return new(Turn.Snapshot, _draft.ToString(), Cancelling, Turn.CanSteer, Turn.FinishRequested, Activity);
    }

    internal void Progress(string? fragment)
    {
        if (fragment is null)
            _draft.Clear();
        else
            _draft.Append(fragment);
    }
}
