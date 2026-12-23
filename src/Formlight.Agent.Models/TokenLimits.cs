namespace Formlight.Agent.Models;

/// <summary>Per-request token limits shared by the provider registry, CLI and Web.</summary>
public static class TokenLimits
{
    /// <summary>Fallback combined input and output allowance when the model limit is unknown.</summary>
    public const int ContextWindow = 400_000;
    /// <summary>Default reserved output, including reasoning.</summary>
    public const int MaxOutput = 128_000;
    /// <summary>Input allowance when reserving the full output budget.</summary>
    public const int DefaultInput = ContextWindow - MaxOutput;

    internal static void Validate(int input, int output, int window = ContextWindow, int maxOutput = MaxOutput)
    {
        if (output < 1 || output > maxOutput || input < 1 || (long)input + output > window)
            throw new InvalidDataException($"输入和输出均须为正数。输出最多 {maxOutput} token，合计最多 {window} token。");
    }

    /// <summary>Resolve the effective per-request allowances for preview and admission.</summary>
    public static (int Input, int Output) Resolve(ModelCapabilities caps, ModelBudget? budget, ModelPreset? preset,
        int input, int output)
    {
        var maximum = caps.ContextWindow ?? ContextWindow;
        var window = (preset?.Window ?? budget?.Window) switch
        {
            null => Math.Min(input + output, maximum),
            0 => caps.ContextWindow ?? throw new InvalidDataException("请先填写或获取模型最大窗口。"),
            int value when value >= 2 && value <= maximum => value,
            _ => throw new InvalidDataException($"所选窗口超出已知上限 {maximum}，请核对模型能力。")
        };
        var limit = caps.MaxOutputTokens ?? MaxOutput;
        var reserve = preset?.Output ?? budget?.Output ?? Math.Min(output, limit);
        if (reserve >= window && preset?.Output is null && budget?.Output is null)
            reserve = Math.Max(1, window / 3);
        return reserve < 1 || reserve >= window || reserve > limit
            ? throw new InvalidDataException($"预留输出必须小于窗口 {window} 且不超过 {limit}。")
            : (window - reserve, reserve);
    }
}
