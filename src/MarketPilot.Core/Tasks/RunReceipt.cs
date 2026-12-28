namespace MarketPilot.Core.Tasks;

/// <summary>
/// What one run has verifiably bought, for the player to read after it ends (D-130). An entry that does not keep a stock
/// level wants its whole quantity again in the next run (D-062), so after a halt this is what stops a second, unwanted
/// purchase of the same things.
/// </summary>
public sealed class RunReceipt
{
    private readonly List<(string Name, bool Hq, long Units, ulong Cost, string Unit, bool KeepsStock)> lines = [];

    public bool Empty => lines.Count == 0;

    /// <summary>Something bought here would be bought again, in full, by a new run.</summary>
    public bool WouldRepeat => lines.Any(l => !l.KeepsStock);

    public void Clear() => lines.Clear();

    /// <param name="unit">What was paid with: "gil", or the currency's name.</param>
    public void Add(string name, bool hq, long units, ulong cost, string unit, bool keepsStock) =>
        lines.Add((name, hq, units, cost, unit, keepsStock));

    /// <summary>"16 Iron Ore, 3 Yak Milk HQ for 12,345 gil"; empty when nothing was bought.</summary>
    public string Summary(int most = 8)
    {
        if (Empty) return "";
        var items = lines.GroupBy(l => (l.Name, l.Hq))
            .Select(g => $"{g.Sum(l => l.Units):N0} {g.Key.Name}{(g.Key.Hq ? " HQ" : "")}").ToList();
        var shown = string.Join(", ", items.Take(most)) + (items.Count > most ? $" and {items.Count - most:N0} more" : "");
        var paid = string.Join(" and ", lines.GroupBy(l => l.Unit)
            .Select(g => $"{g.Aggregate(0UL, (sum, l) => sum + l.Cost):N0} {g.Key}"));
        return $"{shown} for {paid}";
    }

    /// <summary>What to say when a run stopped early, or null when nothing was bought and there is nothing to say.</summary>
    public string? AfterEarlyStop() => Empty ? null
        : $"The run stopped early. It had already bought {Summary()}." + (WouldRepeat
            ? " A new run buys the full quantity again for entries that do not keep a stock level: lower or switch off those entries first."
            : "");
}
