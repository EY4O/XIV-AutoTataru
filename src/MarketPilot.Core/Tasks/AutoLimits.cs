using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Tasks;

/// <summary>
/// Automatic buy limits (M13, D-094). The ceiling is the median of recent same-quality sales, which a few outliers
/// cannot drag, plus a margin, and never above what a reachable NPC charges. The budget covers the units still wanted
/// at that ceiling with tax. The run budget stays the hard stop for everything.
/// </summary>
public static class AutoLimits
{
    public const int MinimumSales = 3;
    public static readonly TimeSpan SaleWindow = TimeSpan.FromDays(14);
    public const decimal Tax = 0.05m;

    /// <param name="npcPrice">A reachable NPC's price for this item, if any; it caps the ceiling.</param>
    /// <returns>The ceiling in gil per unit, or null when there is too little recent trade to set one.</returns>
    public static uint? Ceiling(MarketSnapshot market, bool hq, int marginPercent, uint? npcPrice, DateTimeOffset now,
        out string reason)
    {
        var since = (now - SaleWindow).ToUnixTimeSeconds();
        var sales = (market.Data.RecentHistory ?? [])
            .Where(s => s.Hq == hq && s.PricePerUnit > 0 && s.Quantity > 0 && s.Timestamp >= since)
            .Select(s => (decimal)s.PricePerUnit).Order().ToArray();
        var quality = hq ? "HQ" : "NQ";
        if (sales.Length < MinimumSales)
        {
            if (npcPrice is { } npc and > 0)
            {
                reason = $"Only {sales.Length} {quality} sale(s) on {market.World} in 14 days; capped at the NPC's {npc:N0}.";
                return npc;
            }
            reason = $"Only {sales.Length} {quality} sale(s) on {market.World} in the last 14 days, fewer than " +
                     $"{MinimumSales}: no automatic limit. Set one yourself to buy it.";
            return null;
        }
        var middle = sales.Length / 2;
        var median = sales.Length % 2 == 0 ? (sales[middle - 1] + sales[middle]) / 2 : sales[middle];
        var margin = Math.Clamp(marginPercent, 0, 1000);
        var ceiling = (uint)Math.Clamp(decimal.Ceiling(median * (100 + margin) / 100), 1, uint.MaxValue);
        reason = $"Median of {sales.Length} recent {quality} sales on {market.World} is {median:N0}; +{margin}% is {ceiling:N0}";
        if (npcPrice is { } cap and > 0 && cap < ceiling)
        {
            reason += $", capped at the NPC's {cap:N0}";
            ceiling = cap;
        }
        reason += ".";
        return ceiling;
    }

    /// <summary>Enough for the units still wanted at the ceiling, tax included; at least one unit's worth.</summary>
    public static uint Budget(uint ceiling, int wanted) =>
        (uint)Math.Min(decimal.Ceiling(ceiling * (decimal)Math.Max(wanted, 1) * (1 + Tax)), uint.MaxValue);

    /// <summary>Requests that failed one after another before the rest are given up: Universalis is down, not one item.</summary>
    public const int GiveUpAfterFailures = 3;

    /// <summary>
    /// How long working out limits for this many entries may take (D-130). Universalis is asked at most once a second, so
    /// a fixed three minutes stopped a long list halfway. Six seconds each covers slow answers and a retry.
    /// </summary>
    public static TimeSpan FetchDeadline(int entries) =>
        TimeSpan.FromSeconds(Math.Clamp(60 + 6L * Math.Max(0, entries), 180, 3600));

    /// <summary>A worked-out value, capped by what the user typed, if anything (0 means nothing typed).</summary>
    public static uint Capped(uint worked, uint typed) => typed > 0 ? Math.Min(worked, typed) : worked;
}
