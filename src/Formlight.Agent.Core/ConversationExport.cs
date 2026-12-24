using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>Supported user-visible conversation export formats.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExportFormat>))]
public enum ExportFormat
{
    /// <summary>Human-readable Markdown transcript.</summary>
    Markdown,
    /// <summary>Structured UTF-8 JSON Lines (one header line plus one line per turn).</summary>
    Jsonl
}

/// <summary>Scope metadata displayed before exporting so the user can review what will leave the app.</summary>
public sealed record ExportPreview(
    Guid ConversationId,
    string Title,
    string PromptTitle,
    string ProjectId,
    string? Branch,
    string? Commit,
    bool Pinned,
    bool Archived,
    int TurnCount,
    int ToolReceiptCount,
    int AttachmentLabelCount,
    bool HasTruncatedReceipts,
    bool HasReviewScope,
    bool HasGitChanges,
    DateTimeOffset FirstTurnAt,
    DateTimeOffset LastTurnAt);

/// <summary>Exported user-visible conversation payload. Never contains recordings, private reasoning or credentials.</summary>
public sealed record ExportDocument(
    ExportFormat Format,
    string FileName,
    string ContentType,
    string Content,
    ExportPreview Scope);

public sealed partial class ConversationStore
{
    private static readonly JsonSerializerOptions ExportJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter<TurnStatus>(),
            new JsonStringEnumConverter<ToolStatus>(),
            new JsonStringEnumConverter<StopReason>()
        }
    };

    /// <summary>Inspect export scope and counts without packing raw storage files.</summary>
    public ExportPreview PreviewExport(Guid id)
    {
        var (turns, metadata, promptTitle) = LoadForExport(id);
        return BuildExportPreview(id, turns, metadata, promptTitle);
    }

    /// <summary>Export only user-visible, allowed fields of one conversation as Markdown or JSONL.</summary>
    public ExportDocument ExportConversation(Guid id, ExportFormat format, string? workspaceLabel = null)
    {
        if (!Enum.IsDefined(format))
            throw new InvalidDataException("不支持的导出格式。");

        var (turns, metadata, promptTitle) = LoadForExport(id);
        var scope = BuildExportPreview(id, turns, metadata, promptTitle);
        var exportedAt = DateTimeOffset.UtcNow;
        var workspace = string.IsNullOrWhiteSpace(workspaceLabel) ? scope.ProjectId : workspaceLabel.Trim();
        var content = format == ExportFormat.Markdown
            ? RenderMarkdown(scope, turns, workspace, exportedAt)
            : RenderJsonl(scope, turns, workspace, exportedAt);
        var extension = format == ExportFormat.Markdown ? "md" : "jsonl";
        var contentType = format == ExportFormat.Markdown ? "text/markdown; charset=utf-8" : "application/x-ndjson; charset=utf-8";
        var fileName = BuildExportFileName(scope.Title, id, extension);
        return new(format, fileName, contentType, content, scope);
    }

    private (TurnRecord[] Turns, ConversationMetadata Metadata, string PromptTitle) LoadForExport(Guid id)
    {
        var turns = Recent(id).Reverse().ToArray();
        if (turns.Length == 0)
            throw new InvalidDataException("Unknown conversation.");
        var metadata = ReadMetadata(id);
        var promptTitle = DerivePromptTitle(turns[^1]);
        return (turns, metadata, promptTitle);
    }

    private static ExportPreview BuildExportPreview(Guid id, TurnRecord[] turns, ConversationMetadata metadata, string promptTitle)
    {
        var latest = turns[^1];
        var toolCount = 0;
        var attachmentCount = 0;
        var truncatedReceipts = false;
        var hasReview = false;
        var hasGitChanges = false;

        foreach (var turn in turns)
        {
            attachmentCount += turn.AttachmentLabels.Length;
            hasReview |= turn.Review is not null;
            hasGitChanges |= turn.Result.Changes is { Files.IsEmpty: false };
            foreach (var receipt in ToolReceiptText.EnumerateReceipts(turn))
            {
                toolCount++;
                truncatedReceipts |= receipt.Truncated;
            }
        }

        return new(id, metadata.Title ?? promptTitle, promptTitle, latest.Target.ProjectId,
            latest.Target.Branch, latest.Target.Commit, metadata.Pinned, metadata.Archived,
            turns.Length, toolCount, attachmentCount, truncatedReceipts, hasReview, hasGitChanges,
            turns[0].StartedAt, latest.StartedAt);
    }

    private static string RenderMarkdown(ExportPreview scope, TurnRecord[] turns, string workspace, DateTimeOffset exportedAt)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(scope.Title).Append('\n');
        sb.Append('\n');
        sb.Append("- 对话 ID: `").Append(scope.ConversationId.ToString("N")).Append("`\n");
        if (scope.Title != scope.PromptTitle)
            sb.Append("- 原始问题摘要: ").Append(scope.PromptTitle).Append('\n');
        sb.Append("- 工作区: ").Append(workspace).Append('\n');
        if (scope.Branch is not null || scope.Commit is not null)
            sb.Append("- Git 起点: ").Append(scope.Branch ?? scope.Commit).Append('\n');
        sb.Append("- 状态: ").Append(scope.Archived ? "已归档" : scope.Pinned ? "已固定" : "活跃").Append('\n');
        sb.Append("- 轮次数: ").Append(scope.TurnCount).Append('\n');
        sb.Append("- 导出时间 (UTC): ").Append(exportedAt.ToString("O")).Append('\n');

        foreach (var turn in turns)
        {
            sb.Append("\n---\n\n");
            var mode = turn.Review is not null ? "只读审查" : turn.Planning ? "计划" : turn.Editing ? "编辑" : "问答";
            sb.Append("## 第 ").Append(turn.Sequence).Append(" 轮 · ").Append(mode)
                .Append(" · ").Append(turn.Result.Status).Append('\n');
            sb.Append('\n');
            sb.Append("- 时间 (UTC): ").Append(turn.StartedAt.ToString("O")).Append('\n');
            if (turn.Model is not null)
                sb.Append("- 模型: ").Append(turn.Model).Append('\n');
            if (turn.ReasoningEffort is not null)
                sb.Append("- 思考等级: ").Append(turn.ReasoningEffort).Append('\n');
            if (turn.Inherited is { } parent)
                sb.Append("- 分叉来源: ").Append(parent.Source).Append('\n');
            if (turn.Result.TotalUsage() is { } usage)
                sb.Append("- 用量: ").Append(usage.Input).Append(" 输入 / ").Append(usage.Output).Append(" 输出\n");
            if (turn.Result.StopReason is { } stop)
                sb.Append("- 停止原因: ").Append(stop).Append('\n');

            sb.Append("\n### 提问\n\n");
            sb.Append(ToolReceiptText.NormalizeNewlines(turn.Prompt)).Append('\n');

            if (!turn.AttachmentLabels.IsEmpty)
            {
                sb.Append("\n### 附件说明\n\n");
                foreach (var label in turn.AttachmentLabels)
                    sb.Append("- ").Append(label).Append('\n');
            }

            if (turn.Review is { } review)
            {
                sb.Append("\n### 审查范围\n\n");
                sb.Append("- ").Append(review.Description).Append('\n');
                foreach (var path in review.Included)
                    sb.Append("- 已选: `").Append(path).Append("`\n");
                foreach (var omitted in review.Omitted)
                    sb.Append("- 省略: ").Append(omitted).Append('\n');
            }

            if (!turn.Questions.IsEmpty)
            {
                sb.Append("\n### 用户答复\n\n");
                foreach (var q in turn.Questions)
                    sb.Append("- ").Append(q.Id).Append(" · ").Append(q.Text).Append(" — ").Append(q.Pending ? "等待答复" : q.Cancelled ? "已取消" : q.Answer).Append('\n');
            }
            if (!turn.JobEvents.IsEmpty)
            {
                sb.Append("\n### 后台完成事件\n\n");
                foreach (var job in turn.JobEvents)
                    sb.Append("- ").Append(job.JobId).Append(" · ").Append(job.Outcome).Append(" / ").Append(job.Cleanup).Append(" · exit ").Append(job.ExitCode).Append('\n');
            }
            if (!turn.Instructions.IsEmpty)
            {
                sb.Append("\n### 补充指令\n\n");
                foreach (var instruction in turn.Instructions)
                {
                    var delivered = turn.Result.StepFor(instruction.RequestNumber) is not null ? "已送达" : "未确认送达";
                    sb.Append("- [第 ").Append(instruction.RequestNumber).Append(" 次请求 · ").Append(delivered).Append("] ")
                        .Append(ToolReceiptText.NormalizeNewlines(instruction.Text)).Append('\n');
                }
            }

            var receipts = ToolReceiptText.EnumerateReceipts(turn);
            if (!receipts.IsEmpty)
            {
                sb.Append("\n### 工具记录\n");
                foreach (var receipt in receipts)
                {
                    sb.Append("\n#### ").Append(receipt.ToolName).Append(" (`").Append(receipt.CallId)
                        .Append("`) · ").Append(receipt.Status);
                    if (receipt.Truncated)
                        sb.Append(" · 截断");
                    sb.Append('\n');
                    if (!string.IsNullOrWhiteSpace(receipt.Summary))
                        sb.Append("\n参数: `").Append(receipt.Summary.Replace('`', '\'')).Append("`\n");
                    if (!receipt.Paths.IsEmpty)
                        sb.Append("\n路径: ").Append(string.Join(", ", receipt.Paths.Select(p => $"`{p}`"))).Append('\n');
                    if (!receipt.WebSources.IsEmpty)
                    {
                        sb.Append('\n');
                        foreach (var source in receipt.WebSources)
                            sb.Append("- [").Append(source.Title).Append("](").Append(source.Url).Append(")\n");
                    }
                    if (!string.IsNullOrEmpty(receipt.Text))
                    {
                        var fence = SafeFence(receipt.Text);
                        sb.Append('\n').Append(fence).Append('\n')
                            .Append(receipt.Text);
                        if (!receipt.Text.EndsWith('\n'))
                            sb.Append('\n');
                        sb.Append(fence).Append('\n');
                    }
                }
            }

            var compactions = turn.Result.Steps.Where(s => s.Compaction is not null).ToArray();
            if (compactions.Length > 0)
            {
                sb.Append("\n### 上下文摘要\n\n");
                foreach (var step in compactions)
                    sb.Append(ToolReceiptText.NormalizeNewlines(step.Text)).Append('\n');
            }

            if (turn.Answer is { } answer)
            {
                sb.Append("\n### 回答\n\n");
                sb.Append(ToolReceiptText.NormalizeNewlines(answer)).Append('\n');
            }
            else if (turn.Result.Partial is { Text.Length: > 0 } partial)
            {
                sb.Append("\n### 未完成的回答\n\n");
                sb.Append(ToolReceiptText.NormalizeNewlines(partial.Text)).Append('\n');
            }

            if (turn.Result.Changes is { Files.IsEmpty: false } changes)
            {
                sb.Append("\n### Git 变更摘要\n\n");
                foreach (var file in changes.Files)
                    sb.Append("- `").Append(file.Path).Append("`: ").Append(file.Before ?? "..").Append(" -> ").Append(file.After ?? "..").Append('\n');
            }
        }

        return sb.ToString();
    }

    private static string RenderJsonl(ExportPreview scope, TurnRecord[] turns, string workspace, DateTimeOffset exportedAt)
    {
        var sb = new StringBuilder();
        var header = new
        {
            type = "conversation",
            conversationId = scope.ConversationId,
            title = scope.Title,
            promptTitle = scope.PromptTitle,
            projectId = scope.ProjectId,
            workspace,
            branch = scope.Branch,
            commit = scope.Commit,
            pinned = scope.Pinned,
            archived = scope.Archived,
            turnCount = scope.TurnCount,
            exportedAt
        };
        sb.Append(JsonSerializer.Serialize(header, ExportJson)).Append('\n');

        foreach (var turn in turns)
        {
            var receipts = ToolReceiptText.EnumerateReceipts(turn);
            var usage = turn.Result.TotalUsage();
            var line = new
            {
                type = "turn",
                conversationId = turn.ConversationId,
                turnId = turn.TurnId,
                sequence = turn.Sequence,
                startedAt = turn.StartedAt,
                mode = turn.Review is not null ? "review" : turn.Planning ? "plan" : turn.Editing ? "edit" : "ask",
                model = turn.Model,
                reasoningEffort = turn.ReasoningEffort,
                fromQueue = turn.FromQueue,
                questions = turn.Questions.IsEmpty ? null : turn.Questions.ToArray(),
                jobEvents = turn.JobEvents.IsEmpty ? null : turn.JobEvents.ToArray(),
                automaticJob = turn.AutomaticJob,
                status = turn.Result.Status,
                stopReason = turn.Result.StopReason,
                needsReview = turn.NeedsReview,
                inheritedFrom = turn.Inherited is { } inherited
                    ? new { inherited.Source.ConversationId, inherited.Source.Sequence } : null,
                prompt = ToolReceiptText.NormalizeNewlines(turn.Prompt),
                attachmentLabels = turn.AttachmentLabels.IsEmpty ? null : turn.AttachmentLabels.ToArray(),
                instructions = turn.Instructions.IsEmpty ? null : turn.Instructions.Select(i => new
                {
                    requestNumber = i.RequestNumber,
                    delivered = turn.Result.StepFor(i.RequestNumber) is not null,
                    text = ToolReceiptText.NormalizeNewlines(i.Text)
                }).ToArray(),
                review = turn.Review is { } review ? new
                {
                    description = review.Description,
                    included = review.Included.ToArray(),
                    omitted = review.Omitted.ToArray()
                } : null,
                tools = receipts.IsEmpty ? null : receipts.Select(r => new
                {
                    callId = r.CallId,
                    tool = r.ToolName,
                    status = r.Status,
                    summary = r.Summary,
                    paths = r.Paths.IsEmpty ? null : r.Paths.ToArray(),
                    output = string.IsNullOrEmpty(r.Text) ? null : r.Text,
                    truncated = r.Truncated,
                    durationMs = r.DurationMs,
                    webSources = r.WebSources.IsEmpty ? null : r.WebSources.Select(s => new { s.Title, s.Url, s.Read }).ToArray()
                }).ToArray(),
                compactions = turn.Result.Steps.Where(s => s.Compaction is not null).Select(s => new
                {
                    manual = s.Compaction!.Manual,
                    firstTurn = s.Compaction.FirstTurn,
                    throughTurn = s.Compaction.ThroughTurn,
                    summary = ToolReceiptText.NormalizeNewlines(s.Text)
                }).ToArray() is { Length: > 0 } summaries ? summaries : null,
                answer = turn.Answer is { } answer ? ToolReceiptText.NormalizeNewlines(answer) : null,
                partialAnswer = turn.Result.Partial is { Text.Length: > 0 } partial
                    ? new { text = ToolReceiptText.NormalizeNewlines(partial.Text), partial.Reason } : null,
                gitChanges = turn.Result.Changes is { Files.IsEmpty: false } changes ? new
                {
                    changes.Start,
                    changes.End,
                    files = changes.Files.Select(f => new { f.Path, f.Previous, f.Before, f.After, f.Changed }).ToArray()
                } : null,
                usage = usage is { } total ? new { total.Input, total.Output, requests = turn.Result.RequestNumber } : null
            };
            sb.Append(JsonSerializer.Serialize(line, ExportJson)).Append('\n');
        }

        return sb.ToString();
    }

    private static string SafeFence(string text)
    {
        var maxRun = 0;
        var current = 0;
        foreach (var ch in text)
        {
            if (ch == '`')
            {
                current++;
                if (current > maxRun)
                    maxRun = current;
            }
            else
            {
                current = 0;
            }
        }
        return new string('`', Math.Max(3, maxRun + 1));
    }

    private static string BuildExportFileName(string title, Guid id, string extension)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder();
        foreach (var ch in title)
        {
            if (char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0 || ch is '/' or '\\')
                builder.Append('-');
            else if (char.IsWhiteSpace(ch))
                builder.Append('-');
            else
                builder.Append(ch);
        }
        var stem = builder.ToString().Trim('-');
        if (stem.Length > 40)
            stem = stem[..Utf16Text.PrefixEnd(stem, 40)].Trim('-');
        if (stem.Length == 0)
            stem = "conversation";
        return $"formlight-{stem}-{id.ToString("N")[..8]}.{extension}";
    }
}
