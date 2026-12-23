using System.Text.Json.Serialization;

namespace Formlight.Agent.Models;

/// <summary>Only capabilities known for this specific deployment. Null fields are unknown.</summary>
public sealed record ModelCapabilities(int? ContextWindow = null, int? MaxOutputTokens = null,
    string? InputModalities = null, bool? Tools = null, bool? Reasoning = null, string? Efforts = null)
{
    /// <summary>Unknown image capability requires explicit model configuration before upload.</summary>
    [JsonIgnore]
    public bool AcceptsImages => InputModalities?.Split(',').Contains("image") == true;

    internal ModelCapabilities Overlay(ModelCapabilities manual)
    {
        return new(manual.ContextWindow ?? ContextWindow, manual.MaxOutputTokens ?? MaxOutputTokens,
            manual.InputModalities ?? InputModalities, manual.Tools ?? Tools, manual.Reasoning ?? Reasoning,
            manual.Efforts ?? Efforts);
    }

    internal void Validate()
    {
        if (ContextWindow is < 2 || MaxOutputTokens is < 1 ||
            InputModalities?.Split(',').Any(s => s.Length is 0 or > 32 || !s.All(char.IsAsciiLetter)) == true)
        {
            throw new InvalidDataException("请核对模型窗口、输出上限与输入类型。");
        }
    }
}

/// <summary>Window 0 follows the model maximum. Null values inherit the base model or provider settings.</summary>
public sealed record ModelBudget(int? Window = null, int? Output = null);

/// <summary>Named changes to one model, with no connection or credential fields.</summary>
public sealed record ModelPreset(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Effort = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Window = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Output = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Requests = null);

/// <summary>Manual edits take precedence over directory metadata. The source remains visible after refresh.</summary>
public sealed record ModelSettings(ModelCapabilities? Capabilities = null, ModelBudget? Budget = null,
    TokenRates? Rates = null, DateTimeOffset? UpdatedAt = null);

/// <summary>One complete listing saved only after every page has been validated.</summary>
public sealed record ModelDirectory(string Endpoint, DateTimeOffset FetchedAt,
    IReadOnlyDictionary<string, ModelCapabilities> Models, string[] Removed);
