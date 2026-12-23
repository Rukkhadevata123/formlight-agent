using System.Collections.Immutable;

namespace Formlight.Agent.Core;

/// <summary>A public address observed by the tool. Read distinguishes a fetched page from a search hit.</summary>
public sealed record WebSource(string Title, string Url, bool Read);

/// <summary>One external lookup or a reference to an earlier lookup in this turn.</summary>
public sealed record WebReceipt(string Provider, ImmutableArray<WebSource> Sources, decimal? EstimatedCny,
    Guid? ReusedFrom = null);

/// <summary>Web API calls are billed independently of the model's requests and tokens.</summary>
public sealed record WebUsage(string Provider, int Searches, int Fetches, int Reused, decimal EstimatedCny,
    int Unknown, ImmutableArray<WebSource> Sources)
{
    /// <summary>Derive totals from accepted receipts, keeping the most informative source for each URL.</summary>
    public static WebUsage? From(TurnResult turn)
    {
        string? provider = null;
        var searches = 0;
        var fetches = 0;
        var reused = 0;
        var unknown = 0;
        var amount = 0m;
        Dictionary<string, WebSource> sources = [];
        foreach (var (call, result) in turn.Steps.SelectMany(s => s.Exchanges))
        {
            if (result.Web is not { } web)
                continue;
            provider = web.Provider;
            if (web.ReusedFrom.HasValue)
            {
                reused++;
                continue;
            }
            if (call.Name == "web_search")
                searches++;
            else
                fetches++;
            if (web.EstimatedCny is { } fee)
                amount += fee;
            else
                unknown++;
            foreach (var source in web.Sources)
            {
                if (source.Read || !sources.ContainsKey(source.Url))
                    sources[source.Url] = source;
            }
        }
        return provider is null ? null : new(provider, searches, fetches, reused, amount, unknown, [.. sources.Values]);
    }
}
