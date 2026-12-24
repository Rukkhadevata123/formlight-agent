using System.Text.Json.Serialization;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models;

/// <summary>Only explicitly configured values. Omitted fields inherit independently.</summary>
public sealed record HarnessOverrides(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AutoCompact = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? CompactAtPercent = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SummaryTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RecentExchangeChars = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? FactChars = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ToolBatchTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ToolItemTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PriorityToolTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? InstructionTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SkillIndexTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SkillDescriptionTokens = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? OmitSkillDescriptions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RepeatLimit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CompactPrompt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? UseMemories = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ProposeMemories = null)
{
    /// <summary>Shared numeric bounds for validation and the browser form.</summary>
    public static (int Min, int Max) Bounds(string name)
    {
        return name switch
        {
            "compactAtPercent" => (10, 100),
            "summaryTokens" => (64, 16384),
            "recentExchangeChars" => (0, 8192),
            "factChars" => (512, 8192),
            "toolBatchTokens" => (128, 65536),
            "toolItemTokens" => (64, 16384),
            "priorityToolTokens" => (64, 16384),
            "instructionTokens" => (64, 16384),
            "skillIndexTokens" => (64, 8192),
            "skillDescriptionTokens" => (8, 512),
            "repeatLimit" => (1, 31),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    internal void Validate(bool project)
    {
        Range("compactAtPercent", CompactAtPercent);
        Range("summaryTokens", SummaryTokens);
        Range("recentExchangeChars", RecentExchangeChars);
        Range("factChars", FactChars);
        Range("toolBatchTokens", ToolBatchTokens);
        Range("toolItemTokens", ToolItemTokens);
        Range("priorityToolTokens", PriorityToolTokens);
        Range("instructionTokens", InstructionTokens);
        Range("skillIndexTokens", SkillIndexTokens);
        Range("skillDescriptionTokens", SkillDescriptionTokens);
        Range("repeatLimit", RepeatLimit);
        if (CompactPrompt is not null && (project || string.IsNullOrWhiteSpace(CompactPrompt) ||
            CompactPrompt.Length > 2048 || CompactPrompt.Contains('\0')))
        {
            throw new InvalidDataException("compactPrompt 仅可在全局设置，长度为 1 至 2,048 个字符。");
        }

        static void Range(string name, int? value)
        {
            var (min, max) = Bounds(name);
            if (value < min || value > max)
                throw new InvalidDataException($"{name} 必须在 {min} 到 {max} 之间。");
        }
    }
}

/// <summary>Local checkouts must match both the registered directory identity and the saved path.</summary>
internal sealed record ProjectHarness(string Root, HarnessOverrides Settings);

/// <summary>A snapshot for preview or admission. Project overrides come only from the user's profile.</summary>
public sealed record HarnessSettings(string? Root, string? DirectoryId, HarnessOverrides User, HarnessOverrides Project)
{
    /// <summary>Resolve before building history, loading instructions or opening the first model stream.</summary>
    public HarnessPolicy Resolve(ProviderChoice model, bool editing, string? effort, bool reviewing = false,
        ProviderChoice? summaryModel = null)
    {
        var policy = Preview(model, summaryModel);
        List<EffectiveSetting> report = [.. policy.Report];
        if (reviewing && policy.ProposeMemories)
        {
            policy = policy with { ProposeMemories = false };
            var index = report.FindIndex(s => s.Name == "proposeMemories");
            var entry = new EffectiveSetting("proposeMemories", index >= 0 ? report[index].Source : "default",
                bool.FalseString, "只读审查模式不产生新记忆");
            if (index >= 0)
                report[index] = entry;
            else
                report.Add(entry);
        }
        AddModel(report, model, editing, effort);
        return policy with { Report = [.. report] };
    }

    /// <summary>Preview only harness values, without assuming a mode or a one-off reasoning override.</summary>
    public HarnessPolicy Preview(ProviderChoice? model, ProviderChoice? summaryModel = null)
    {
        var defaults = HarnessPolicy.Default;
        var selected = new HarnessPolicy(
            AutoCompact: Project.AutoCompact ?? User.AutoCompact ?? defaults.AutoCompact,
            CompactAtPercent: Project.CompactAtPercent ?? User.CompactAtPercent ?? defaults.CompactAtPercent,
            SummaryTokens: Project.SummaryTokens ?? User.SummaryTokens ?? defaults.SummaryTokens,
            RecentExchangeChars: Project.RecentExchangeChars ?? User.RecentExchangeChars ?? defaults.RecentExchangeChars,
            FactChars: Project.FactChars ?? User.FactChars ?? defaults.FactChars,
            ToolBatchTokens: Project.ToolBatchTokens ?? User.ToolBatchTokens ?? defaults.ToolBatchTokens,
            ToolItemTokens: Project.ToolItemTokens ?? User.ToolItemTokens ?? defaults.ToolItemTokens,
            PriorityToolTokens: Project.PriorityToolTokens ?? User.PriorityToolTokens ?? defaults.PriorityToolTokens,
            InstructionTokens: Project.InstructionTokens ?? User.InstructionTokens ?? defaults.InstructionTokens,
            SkillIndexTokens: Project.SkillIndexTokens ?? User.SkillIndexTokens ?? defaults.SkillIndexTokens,
            SkillDescriptionTokens: Project.SkillDescriptionTokens ?? User.SkillDescriptionTokens ?? defaults.SkillDescriptionTokens,
            OmitSkillDescriptions: Project.OmitSkillDescriptions ?? User.OmitSkillDescriptions ?? defaults.OmitSkillDescriptions,
            RepeatLimit: Project.RepeatLimit ?? User.RepeatLimit ?? defaults.RepeatLimit,
            UseMemories: Project.UseMemories ?? User.UseMemories ?? defaults.UseMemories,
            ProposeMemories: Project.ProposeMemories ?? User.ProposeMemories ?? defaults.ProposeMemories)
        {
            CompactPrompt = User.CompactPrompt
        };
        var summaryLimit = summaryModel?.MaxOutputTokens ?? model?.MaxOutputTokens ?? TokenLimits.MaxOutput;
        var policy = selected.ForWindow(model?.MaxInputTokens ?? TokenLimits.DefaultInput,
            model?.MaxOutputTokens ?? TokenLimits.MaxOutput, summaryLimit);
        List<EffectiveSetting> report = [];
        Add("autoCompact", Project.AutoCompact, User.AutoCompact, policy.AutoCompact);
        Add("compactAtPercent", Project.CompactAtPercent, User.CompactAtPercent, policy.CompactAtPercent);
        Add("summaryTokens", Project.SummaryTokens, User.SummaryTokens, policy.SummaryTokens, selected.SummaryTokens,
            summaryModel is not null ? "摘要模型输出上限" : "模型输出上限");
        Add("recentExchangeChars", Project.RecentExchangeChars, User.RecentExchangeChars, policy.RecentExchangeChars);
        Add("factChars", Project.FactChars, User.FactChars, policy.FactChars);
        Add("toolBatchTokens", Project.ToolBatchTokens, User.ToolBatchTokens, policy.ToolBatchTokens, selected.ToolBatchTokens, "输入上限的 1/3");
        Add("toolItemTokens", Project.ToolItemTokens, User.ToolItemTokens, policy.ToolItemTokens, selected.ToolItemTokens, "整批工具预算");
        Add("priorityToolTokens", Project.PriorityToolTokens, User.PriorityToolTokens, policy.PriorityToolTokens, selected.PriorityToolTokens, "整批工具预算");
        Add("instructionTokens", Project.InstructionTokens, User.InstructionTokens, policy.InstructionTokens, selected.InstructionTokens, "输入上限的 1/8");
        Add("skillIndexTokens", Project.SkillIndexTokens, User.SkillIndexTokens, policy.SkillIndexTokens, selected.SkillIndexTokens, "输入上限的 1/10");
        Add("skillDescriptionTokens", Project.SkillDescriptionTokens, User.SkillDescriptionTokens, policy.SkillDescriptionTokens, selected.SkillDescriptionTokens, "隐藏技能说明选项");
        Add("omitSkillDescriptions", Project.OmitSkillDescriptions, User.OmitSkillDescriptions, policy.OmitSkillDescriptions);
        Add("repeatLimit", Project.RepeatLimit, User.RepeatLimit, policy.RepeatLimit);
        Add("useMemories", Project.UseMemories, User.UseMemories, policy.UseMemories);
        Add("proposeMemories", Project.ProposeMemories, User.ProposeMemories, policy.ProposeMemories);
        report.Add(policy.CompactPrompt is null ? new("compactPrompt", "default", "built-in")
            : new("compactPrompt", "user", "custom"));
        return policy with { Report = [.. report] };

        void Add<T>(string name, T? project, T? user, T value, T? requested = null, string? limit = null) where T : struct
        {
            var source = project.HasValue ? "project" : user.HasValue ? "user" : "default";
            var adjustment = requested.HasValue && !requested.Value.Equals(value) ? $"设定 {requested}，受{limit}限制" : null;
            report.Add(new(name, source, value.ToString()!, adjustment));
        }
    }

    private static void AddModel(List<EffectiveSetting> report, ProviderChoice model, bool editing, string? effort)
    {
        var preset = model.Overrides;
        var budget = model.Settings.Budget;
        var window = preset?.Window ?? budget?.Window ?? model.ProviderInput + model.ProviderOutput;
        var actualWindow = model.MaxInputTokens + model.MaxOutputTokens;
        var output = preset?.Output ?? budget?.Output ?? model.ProviderOutput;
        report.Add(new("window", Source(preset?.Window, budget?.Window), actualWindow.ToString(),
            window == 0 ? "使用模型上限" : window != actualWindow ? $"设定 {window}，受模型窗口限制" : null));
        report.Add(new("maxOutputTokens", Source(preset?.Output, budget?.Output), model.MaxOutputTokens.ToString(),
            output == model.MaxOutputTokens ? null : $"设定 {output}，受窗口或模型输出限制"));
        report.Add(new("maxInputTokens", "derived", model.MaxInputTokens.ToString(), "窗口扣除预留输出"));
        report.Add(new("maxRequests", preset?.Requests is not null ? "preset" : "provider",
            model.RequestLimit(editing).ToString(), editing && model.MaxEditRequests.HasValue ? "使用编辑上限" : null));
        report.Add(new("reasoningEffort", effort is not null ? "turn" : preset?.Effort is not null ? "preset" : "model",
            model.ResolveEffort(effort) ?? "omit"));

        static string Source(int? preset, int? model)
        {
            return preset.HasValue ? "preset" : model.HasValue ? "model" : "provider";
        }
    }
}
