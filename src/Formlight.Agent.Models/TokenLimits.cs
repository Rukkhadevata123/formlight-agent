namespace Formlight.Agent.Models;

/// <summary>Per-request token limits shared by the provider registry, CLI and Web.</summary>
public static class TokenLimits
{
    /// <summary>Combined input and reserved output for one model request.</summary>
    public const int ContextWindow = 400_000;
    /// <summary>Maximum generation allowance, including any reasoning tokens counted by the provider.</summary>
    public const int MaxOutput = 128_000;
    /// <summary>Input allowance when reserving the full output budget.</summary>
    public const int DefaultInput = ContextWindow - MaxOutput;

    internal static void Validate(int input, int output)
    {
        if (output is < 1 or > MaxOutput || input < 1 || input > ContextWindow - output)
            throw new InvalidDataException($"输入和输出均须为正数。输出最多 {MaxOutput} token，合计最多 {ContextWindow} token。");
    }
}
