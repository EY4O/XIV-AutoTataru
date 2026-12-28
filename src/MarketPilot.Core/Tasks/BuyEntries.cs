using MarketPilot.Core.Config;

namespace MarketPilot.Core.Tasks;

/// <summary>
/// One item and quality a run will buy, built from every active Buy List entry for it (D-086).
/// </summary>
/// <param name="Item">What the run buys. A lone entry is used as it is; several entries become one combined entry.</param>
/// <param name="Sources">The Buy List entries that asked for it, in list order.</param>
/// <param name="Conflict">Why these entries cannot be combined, or null when they can.</param>
public sealed record MergedBuy(BuyItem Item, IReadOnlyList<BuyItem> Sources, string? Conflict);

public static class BuyEntries
{
    /// <summary>
    /// Combines active entries that share an item and quality, for example the same ore needed by two groups.
    /// One-off quantities add up; stock levels take the highest, since holding that many satisfies every group.
    /// The strictest limits win: the lowest set ceiling, the set item budgets added together, and overshoot only
    /// when every entry allows it. A limit left at 0 never loosens another entry's limit.
    /// </summary>
    /// <remarks>
    /// Market-board entries only. A currency-shop entry (M20, D-125) has no gil price, so price scans, routes and market
    /// runs must never see it; they all start here.
    /// </remarks>
    public static IReadOnlyList<MergedBuy> Merge(BuyingSettings settings) => settings.Items
        .Where(i => i.Source == BuySource.Market && settings.Active(i))
        .GroupBy(i => (i.ItemId, i.Hq))
        .Select(g => Combine(g.ToList()))
        .ToList();

    /// <summary>The active currency-shop entries, in list order (M20, D-125). They are never combined: each names its own exchange.</summary>
    public static IReadOnlyList<BuyItem> CurrencyShop(BuyingSettings settings) => settings.Items
        .Where(i => i.Source == BuySource.CurrencyShop && settings.Active(i))
        .ToList();

    private static MergedBuy Combine(List<BuyItem> sources)
    {
        var first = sources[0];
        if (sources.Count == 1) return new(first, sources, null);
        if (sources.Select(s => s.KeepInStock).Distinct().Count() > 1)
            return new(first, sources, "Some entries for this item keep a stock level and others buy a fixed amount; " +
                "set them all the same way.");
        if (sources.Select(s => s.Limits).Distinct().Count() > 1)
            return new(first, sources, "Some entries for this item use automatic limits and others your own; " +
                "set them all the same way.");

        var stock = first.KeepInStock;
        var quantity = stock ? sources.Max(s => (long)s.Quantity) : sources.Sum(s => (long)s.Quantity);
        if (!stock && quantity > BuyItem.MaxQuantity)
            return new(first, sources, $"Together the entries for this item ask for {quantity:N0}, over the " +
                $"{BuyItem.MaxQuantity:N0} one run can buy. Lower a quantity or switch one of them off.");
        var ceilings = sources.Where(s => s.MaxUnitPrice > 0).Select(s => s.MaxUnitPrice).ToList();
        var budgets = sources.Where(s => s.MaxSpend > 0).Sum(s => (long)s.MaxSpend);
        var combined = new BuyItem
        {
            // The first entry's id keeps the run ledger stable for as long as the list is unchanged.
            Id = first.Id,
            ItemId = first.ItemId,
            Name = first.Name,
            Hq = first.Hq,
            Enabled = true,
            KeepInStock = stock,
            // Auto entries combine the same way: the typed caps below still cap the worked-out limits (D-094).
            Limits = first.Limits,
            Quantity = (int)Math.Min(quantity, int.MaxValue),
            AllowOvershoot = sources.All(s => s.AllowOvershoot),
            MaxOvershootPercent = sources.Min(s => s.MaxOvershootPercent),
            MaxUnitPrice = ceilings.Count > 0 ? ceilings.Min() : 0,
            MaxSpend = (uint)Math.Min(budgets, uint.MaxValue),
        };
        return new(combined, sources, null);
    }
}
