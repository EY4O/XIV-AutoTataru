using MarketPilot.Core.Config;

namespace MarketPilot.Core.Tasks;

/// <summary>
/// The price limits a route was planned with (D-135). A route picks its worlds by what fits those limits, so once one of
/// them changes it may travel for nothing, and it is not offered for approval any more.
/// </summary>
public sealed class RouteLimits
{
    private readonly int margin;
    private readonly bool vendorItemsOnMarket;
    private readonly Dictionary<(uint, bool), (LimitMode, uint, uint)> entries;

    private RouteLimits(int margin, bool vendorItemsOnMarket, Dictionary<(uint, bool), (LimitMode, uint, uint)> entries)
    {
        this.margin = margin; this.vendorItemsOnMarket = vendorItemsOnMarket; this.entries = entries;
    }

    /// <summary>The limits in these settings now, for the entries as a run would combine them.</summary>
    public static RouteLimits Of(BuyingSettings settings) => new(settings.ImportMarginPercent, settings.VendorItemsOnMarket,
        BuyEntries.Merge(settings).ToDictionary(m => (m.Item.ItemId, m.Item.Hq),
            m => (m.Item.Limits, m.Item.MaxUnitPrice, m.Item.MaxSpend)));

    /// <summary>
    /// Whether a route planned with these limits still fits <paramref name="now"/>. Entries added since are not on the
    /// route, and the run itself refuses when one of the route's own has gone, so only the shared ones are compared. The
    /// margin counts only while an entry of the route uses automatic limits.
    /// </summary>
    public bool StillHold(RouteLimits now) => vendorItemsOnMarket == now.vendorItemsOnMarket &&
        (margin == now.margin || entries.Values.All(e => e.Item1 != LimitMode.Auto)) &&
        entries.All(e => !now.entries.TryGetValue(e.Key, out var current) || current == e.Value);
}
