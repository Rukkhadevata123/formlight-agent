using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Formlight.Agent.Core;

/// <summary>One non-secret setting as it applied when the host admitted a turn.</summary>
public sealed record EffectiveSetting(string Name, string Source, string Value,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Adjustment = null);

/// <summary>Immutable policy for one turn. Only the safe report is copied into history.</summary>
public sealed record HarnessPolicy(
    bool AutoCompact = true, int CompactAtPercent = 80, int SummaryTokens = 2048,
    int RecentExchangeChars = 2048, int FactChars = 6144,
    int ToolBatchTokens = 12288, int ToolItemTokens = 2048, int PriorityToolTokens = 4096,
    int InstructionTokens = 4096, int SkillIndexTokens = 2048, int SkillDescriptionTokens = 64,
    bool OmitSkillDescriptions = false, int RepeatLimit = 2,
    bool UseMemories = true, bool ProposeMemories = true)
{
    /// <summary>Defaults for callers without a profile.</summary>
    public static HarnessPolicy Default { get; } = new();

    /// <summary>Optional user guidance for summaries only. Never serialize the prompt into diagnostics.</summary>
    [JsonIgnore]
    public string? CompactPrompt { get; init; }

    /// <summary>Sources and adjustments computed by the host, independent of later profile edits.</summary>
    public ImmutableArray<EffectiveSetting> Report { get; init; } = [];

    /// <summary>Apply model limits even for standalone calls outside the Web and CLI hosts.</summary>
    public HarnessPolicy ForWindow(int input, int output, int? summaryOutput = null)
    {
        var batch = Math.Min(ToolBatchTokens, input / 3);
        return this with
        {
            ToolBatchTokens = batch,
            ToolItemTokens = Math.Min(ToolItemTokens, batch),
            PriorityToolTokens = Math.Min(PriorityToolTokens, batch),
            SummaryTokens = Math.Min(SummaryTokens, summaryOutput ?? output),
            InstructionTokens = Math.Min(InstructionTokens, input / 8),
            SkillIndexTokens = Math.Min(SkillIndexTokens, input / 10),
            SkillDescriptionTokens = OmitSkillDescriptions ? 0 : SkillDescriptionTokens
        };
    }
}
