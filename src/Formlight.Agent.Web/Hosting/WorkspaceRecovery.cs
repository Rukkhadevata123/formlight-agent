using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Execution.Patching;
using Formlight.Execution.Recovery;

namespace Formlight.Agent.Web.Hosting;

// A circuit may retain a read-only ticket, never a workspace lease or a live recovery engine.
internal sealed class RecoveryTicket(TurnLocation source, WorkspaceBinding target, PatchCommitSummary receipt, RecoveryReview review)
{
    private int _used;
    internal TurnLocation Source { get; } = source;
    internal WorkspaceBinding Target { get; } = target;
    internal PatchCommitSummary Receipt { get; } = receipt;
    internal RecoveryPreviewResult Preview { get; } = review.Preview;
    internal bool CanRestore { get; } = review.Preparation is not null && review.Preview.Diff is not null;

    internal void Consume()
    {
        if (!CanRestore || Interlocked.Exchange(ref _used, 1) != 0)
            throw new InvalidDataException("恢复预览不可用或已消费，请重新预览。");
    }
}

// Local host only. No model tool exposes these operations.
internal static class WorkspaceRecovery
{
    internal static PatchCommitSummary Receipt(TurnRecord turn, Guid change)
    {
        if (turn.Inherited is not null || turn.NeedsReview || !turn.Editing ||
            turn.Target.Host != $"local:{Environment.MachineName}" || turn.Target.DirectoryId is null)
        {
            throw new InvalidDataException("仅支持已核实的本机补丁记录。远程记录请在 MiniMcp 管理页处理。");
        }
        foreach (var exchange in turn.Result.Steps.SelectMany(s => s.Exchanges))
        {
            if (exchange.Call.Name != "commit_patch" || exchange.Result.Status != ToolStatus.Completed)
                continue;
            using var json = JsonDocument.Parse(exchange.Result.Content);
            var root = json.RootElement;
            if (!root.TryGetProperty("outcome", out var outcome) || !outcome.ValueEquals("Completed") ||
                !root.TryGetProperty("cleanup", out var cleanup) || cleanup.GetString() is not ("Complete" or "NotStarted") ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("commit", out var commit) || commit.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("patch", out var proof) || proof.ValueKind != JsonValueKind.Object ||
                !proof.TryGetProperty("recordVerified", out var verified) || verified.ValueKind != JsonValueKind.True ||
                !proof.TryGetProperty("verifiedState", out var state) || !state.ValueEquals("Committed") ||
                !proof.TryGetProperty("cleanupIncomplete", out var incomplete) || incomplete.ValueKind != JsonValueKind.False)
            {
                continue;
            }
            var receipt = commit.Deserialize<PatchCommitSummary>(JsonSerializerOptions.Web);
            if (receipt is { State: "Committed", CleanupIncomplete: false } && receipt.ChangeId == change && receipt.RunId != Guid.Empty &&
                proof.TryGetProperty("changeId", out var id) && id.TryGetGuid(out var recorded) && recorded == change &&
                proof.TryGetProperty("runId", out var run) && run.TryGetGuid(out var recordedRun) && recordedRun == receipt.RunId)
            {
                return receipt;
            }
        }
        throw new InvalidDataException("所选轮次没有此笔已提交的补丁回执。");
    }

    internal static Task<RecoveryTicket> ReviewAsync(ConversationStore store, Checkout checkout,
        TurnLocation source, Guid change, CancellationToken token)
    {
        var turn = ReadOrigin(store, source);
        var receipt = Receipt(turn, change);
        return WithRecoveryAsync(checkout, turn.Target, async recovery =>
        {
            var review = await recovery.ReviewAsync(change, token);
            VerifyReceipt(review.Preview, receipt);
            return new RecoveryTicket(source, turn.Target, receipt, review);
        }, token);
    }

    internal static Task<RecoveryRestoreResult> RestoreAsync(ConversationStore store, Checkout checkout,
        RecoveryTicket ticket, CancellationToken token)
    {
        ticket.Consume();
        var turn = ReadOrigin(store, ticket.Source);
        return turn.Target != ticket.Target || Receipt(turn, ticket.Receipt.ChangeId) != ticket.Receipt
            ? throw new InvalidDataException("原轮次或补丁回执已变化。")
            : WithRecoveryAsync(checkout, ticket.Target, async recovery =>
        {
            var review = await recovery.ReviewAsync(ticket.Receipt.ChangeId, token);
            VerifyReceipt(review.Preview, ticket.Receipt);
            var displayed = ticket.Preview;
            var current = review.Preview;
            if (review.Preparation is not { } preparation || displayed.Diff != current.Diff ||
                displayed.Statistics != current.Statistics || !displayed.Changes.SequenceEqual(current.Changes) ||
                current.RecordState != displayed.RecordState)
            {
                throw new InvalidDataException("反向差异或文件状态已改变，不能执行旧预览。请重新核对。");
            }

            // The engine's one-use preparation revalidates the record, physical files and revision
            // under its mutation lock before writing. The host exclusively owns the slot until cleanup.
            return await recovery.RestoreAsync(preparation, token);
        }, token);
    }

    private static TurnRecord ReadOrigin(ConversationStore store, TurnLocation source)
    {
        var turn = store.At(source.ConversationId, source.Sequence);
        return turn.Location == source ? turn : throw new InvalidDataException("原轮次已变化。");
    }

    private static void VerifyReceipt(RecoveryPreviewResult preview, PatchCommitSummary receipt)
    {
        if (preview.ChangeId != receipt.ChangeId || preview.RecordRunId != receipt.RunId)
            throw new InvalidDataException("本机恢复记录与原补丁回执不匹配。");
    }

    private static Task<T> WithRecoveryAsync<T>(Checkout checkout, WorkspaceBinding expected,
        Func<LocalRecoverySession, Task<T>> operation, CancellationToken token)
    {
        return checkout.Id != expected.ProjectId || checkout.Identity != expected.DirectoryId || checkout.Slot is not { } slot
            ? throw new InvalidDataException("原工作区不可用或目录身份已改变。")
            : slot.ExclusiveAsync(async host =>
        {
            await using var session = await host.OpenAsync(expected.ProjectId, expected.WorkspaceId, cancellationToken: token);
            return session.Target != expected
                ? throw new InvalidDataException("原工作区绑定或 Git 引用已改变。")
                : await operation(host.Recovery(expected.ProjectId, expected.WorkspaceId));
        }, token);
    }
}
