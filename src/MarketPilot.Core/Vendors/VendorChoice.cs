using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Core.Vendors;

/// <summary>An NPC chosen over the market for one entry, and what buying there would cost.</summary>
/// <param name="Saving">Gil saved against the market's best offer for the same units, or null when the market had none.</param>
public sealed record VendorPick(VendorOffer Offer, int Units, ulong Total, long? Saving, string Reason);

/// <summary>
/// Whether an NPC beats the market for an entry, and which NPC to go to (M12, D-091). The user's rule: use a vendor
/// only when it is cheaper. Advisory: the player is guided to the NPC and buys by hand; nothing here spends gil.
/// </summary>
public static class VendorChoice
{
    /// <summary>
    /// The NPC to visit: one in the current zone first, then one in the preferred city, then the cheapest teleport
    /// (free, then favourite, then by fee), as market teleports are ranked (D-082, D-087). Unreachable offers — in
    /// another zone the teleport cannot reach — are never chosen.
    /// </summary>
    /// <param name="teleportRank">A zone's teleport rank (lower is better), or null when the player cannot teleport there.</param>
    public static VendorOffer? Choose(IReadOnlyList<VendorOffer> offers, uint currentTerritory, uint preferredTerritory,
        Func<uint, long?> teleportRank)
    {
        VendorOffer? best = null;
        long bestRank = long.MaxValue;
        foreach (var offer in offers)
        {
            var territory = offer.Place.TerritoryId;
            long? rank = territory == currentTerritory ? long.MinValue
                : teleportRank(territory) is { } cost ? (territory == preferredTerritory ? long.MinValue + 1 : cost)
                : null;
            if (rank is not { } r || r >= bestRank) continue;
            best = offer; bestRank = r;
        }
        return best;
    }

    /// <summary>
    /// The vendor wins only when strictly cheaper per unit than the market's best whole-stack offer (tax included),
    /// or when the market has nothing within the entry's limits. NPCs sell NQ at a fixed price with no tax, and the
    /// entry's ceiling and budget still apply. Teleport fees are not counted.
    /// </summary>
    public static VendorPick? Decide(BuyItem item, int wanted, ItemScan scan, VendorOffer? offer)
    {
        if (offer is not { Price: > 0 } || item.Hq || wanted <= 0) return null;
        if (item.MaxUnitPrice > 0 && offer.Price > item.MaxUnitPrice) return null;
        var units = item.MaxSpend > 0 ? (int)Math.Min(wanted, item.MaxSpend / offer.Price) : wanted;
        if (units <= 0) return null;
        var total = (ulong)offer.Price * (ulong)units;
        if (scan.Best is { } best)
        {
            var market = Math.Round(best.UnitCost, MidpointRounding.AwayFromZero);
            if (market <= offer.Price) return null;
            var saving = (long)(market * units) - (long)total;
            return new(offer, units, total, saving,
                $"{offer.NpcName} ({offer.Place.Zone}) sells at {offer.Price:N0} gil against about {market:N0} on the market.");
        }
        return new(offer, units, total, null,
            $"{offer.NpcName} ({offer.Place.Zone}) sells at {offer.Price:N0} gil; the market has nothing within this entry's limits.");
    }
}
