using Formlight.Agent.Core;

namespace Formlight.Agent.Models;

/// <summary>Prices per million tokens. Cache reads and writes are subsets of the input count.</summary>
public sealed record TokenRates(string Currency, decimal Input, decimal Output, decimal? CacheRead = null,
    decimal? CacheWrite = null)
{
    internal static bool ValidCurrency(string? value)
    {
        return value is { Length: 3 } && value.All(char.IsAsciiLetterUpper);
    }

    internal void Validate()
    {
        if (!ValidCurrency(Currency) || new decimal?[] { Input, Output, CacheRead, CacheWrite }.Any(p => p is < 0 or > 1_000_000_000))
            throw new InvalidDataException("请填写三位大写货币代码和有效的每百万 token 单价。");
    }

    /// <summary>Incomplete or inconsistent counters cannot support an estimate.</summary>
    public RequestCost? Estimate(TokenUsage usage)
    {
        var writes = usage.CacheWrite ?? 0;
        if (usage.CachedInput is not { } reads || reads < 0 || writes < 0 || (long)reads + writes > usage.Input ||
            CacheWrite.HasValue && usage.CacheWrite is null ||
            usage.Output < 0 || reads > 0 && CacheRead is null || writes > 0 && CacheWrite is null)
        {
            return null;
        }
        var input = (usage.Input - reads - writes) * Input / 1_000_000m;
        var output = usage.Output * Output / 1_000_000m;
        var cache = (reads * CacheRead.GetValueOrDefault() + writes * CacheWrite.GetValueOrDefault()) / 1_000_000m;
        return new(Currency, input + cache + output, false, input, cache, output);
    }
}
