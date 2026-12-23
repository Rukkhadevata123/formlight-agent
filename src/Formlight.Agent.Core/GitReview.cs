using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Formlight.Agent.Core;

/// <summary>With both selectors omitted, compare the current index and worktree, including untracked files.</summary>
public sealed record ReviewTarget(string? Commit = null, string? Branch = null)
{
    /// <summary>The requested comparison, not a claim that every file was included.</summary>
    public string Label => Commit is not null ? $"指定提交 · {Commit}" :
        Branch is not null ? $"相对分支 · {Branch}" : "未提交改动";
}

/// <summary>Frozen revision IDs and the actual evidence selected for this turn.</summary>
public sealed record ReviewScope(ReviewTarget Target, string Baseline, string Revision,
    ImmutableArray<string> Included, ImmutableArray<string> Omitted)
{
    /// <summary>Shown alongside the answer and sent together with the diff.</summary>
    public string Description => $"{Target.Label} · {Baseline} → {Revision}";

    // Keep the provider response format out of quotes, summaries and subsequent conversation turns.
    internal TurnResult Render(TurnResult result)
    {
        if (result.Status != TurnStatus.Completed)
            return result;
        var final = result.Steps[^1];
        var text = final.Text.Trim();
        var first = text.IndexOf('\n');
        if (first >= 0 && first + 1 <= text.Length - 3 && text.StartsWith("```", StringComparison.Ordinal) &&
            text.EndsWith("```", StringComparison.Ordinal))
        {
            text = text[(first + 1)..^3];
        }

        try
        {
            var report = JsonSerializer.Deserialize<Report>(text, Json);
            if (report is null || report.Findings.Length > 100 || string.IsNullOrWhiteSpace(report.Limitations) ||
                report.Findings.Any(f => f is null || f.Severity is not ("P0" or "P1" or "P2" or "P3") ||
                    !Included.Contains(f.Path) || f.Line < 1 || string.IsNullOrWhiteSpace(f.Issue) ||
                    string.IsNullOrWhiteSpace(f.Evidence) || string.IsNullOrWhiteSpace(f.Verify)))
            {
                throw new JsonException();
            }

            var answer = new StringBuilder();
            if (report.Findings.Length == 0)
                answer.AppendLine("所列差异中未报告明确问题。");
            foreach (var item in report.Findings.OrderBy(f => f.Severity, StringComparer.Ordinal))
            {
                answer.AppendLine($"### [{item.Severity}] {item.Issue}")
                    .AppendLine($"\n`{item.Path}:{item.Line}`　{item.Evidence}")
                    .AppendLine($"\n**验证建议**　{item.Verify}\n");
            }
            answer.AppendLine("\n**未检查与限制**　" + report.Limitations);
            return result with { Steps = result.Steps.SetItem(result.Steps.Length - 1, final with { Text = answer.ToString() }) };
        }
        catch (JsonException)
        {
            return result with
            {
                Status = TurnStatus.InvalidResponse,
                Error = "审查报告格式或引用位置无效。已保留原文，请核对范围和证据。"
            };
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private sealed record Report(Finding[] Findings, string Limitations);
    private sealed record Finding(string Severity, string Path, int Line, string Issue, string Evidence, string Verify);
}

/// <summary>Two Git XY states and independent proof about the file content at the end of this turn.</summary>
public sealed record GitFileChange(string Path, string? Previous, string? Before, string? After,
    bool? Changed, Guid? VerifiedPatch);

/// <summary>Local observations. Never supplied to a model or used as permission for another operation.</summary>
public sealed record GitChanges(string? Start, string? End, ImmutableArray<GitFileChange> Files,
    string Staged, string Working, string? Warning);
