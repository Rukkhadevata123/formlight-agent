using System.Collections.Immutable;

namespace Formlight.Agent.Core;

/// <summary>Per-request amount in the stated currency. A provider total supersedes any local estimate.</summary>
public sealed record RequestCost(string Currency, decimal Total, bool Reported,
    decimal? Input = null, decimal? Cache = null, decimal? Output = null);

/// <summary>Keep reported and estimated subtotals separate, without converting currencies.</summary>
public sealed record CostSubtotal(string Currency, bool Reported, decimal Amount);

/// <summary>Bounded conversation totals. Missing requests never count as free.</summary>
public sealed record CostSummary(ImmutableArray<CostSubtotal> Totals, int Missing)
{
    /// <summary>Add the completed and partial responses of one turn exactly once.</summary>
    public static CostSummary Include(TurnResult turn, CostSummary? previous = null)
    {
        var amounts = previous?.Totals.ToDictionary(s => (s.Currency, s.Reported), s => s.Amount) ?? [];
        var missing = (previous?.Missing ?? 0) + turn.RequestNumber;
        foreach (var usage in turn.Steps.Select(step => step.Usage).Append(turn.Partial?.Usage))
        {
            if (usage?.Cost is not { } cost)
                continue;
            var key = (cost.Currency, cost.Reported);
            amounts[key] = amounts.GetValueOrDefault(key) + cost.Total;
            missing--;
        }
        return new([.. amounts.Select(p => new CostSubtotal(p.Key.Currency, p.Key.Reported, p.Value))], missing);
    }
}
