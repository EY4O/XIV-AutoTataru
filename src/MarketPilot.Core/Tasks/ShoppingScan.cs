using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Tasks;

/// <summary>What one world would cost to fill an entry, estimated from Universalis listings.</summary>
/// <param name="Total">Gil including estimated market tax; the live board is authoritative.</param>
public sealed record WorldOffer(int WorldId, int Units, ulong Total, int CheapestUnitPrice)
{
    public decimal UnitCost => Units == 0 ? 0m : (decimal)Total / Units;
}

/// <param name="Wanted">Units still wanted when the scan ran.</param>
/// <param name="Offers">Every world that could contribute, cheapest unit cost first.</param>
/// <param name="Home">The current world's offer, for comparison, if it has any.</param>
public sealed record ItemScan(BuyItem Item, int Wanted, IReadOnlyList<WorldOffer> Offers, WorldOffer? Home, string? Note)
{
    public WorldOffer? Best => Offers.Count > 0 ? Offers[0] : null;

    /// <summary>Gil the best world saves against buying the same units at home, or null when there is nothing to compare.</summary>
    public long? Saving => Best is { } best && Home is { } home && best.WorldId != home.WorldId && best.Units > 0
        ? (long)(home.UnitCost * best.Units) - (long)best.Total
        : null;
}

/// <summary>
/// Where an item and quality is listed, and the cheapest whole stack within the entry's limits on each world, tax
/// included (D-098, D-100). A run uses it to skip searches and hops that cannot buy anything.
/// </summary>
/// <param name="Stacks">
/// Per world, every stack within the limits (quantity, tax-inclusive total). Only worlds with one; a listed world
/// missing here has none. Kept whole so a run can tell whether a stack would complete an order (D-101).
/// </param>
public sealed record WorldListings(IReadOnlySet<int> Worlds, IReadOnlyDictionary<int, IReadOnlyList<(uint Quantity, ulong Total)>> Stacks)
{
    /// <summary>The cheapest stack within limits per world, tax included.</summary>
    public IReadOnlyDictionary<int, ulong> CheapestStack => Stacks.ToDictionary(p => p.Key, p => p.Value.Min(s => s.Total));

    /// <param name="ceiling">Gil per unit in force; 0 means none.</param>
    /// <param name="npcPrice">A reachable NPC's price: a stack must be cheaper per unit, tax included (D-093).</param>
    public static WorldListings From(IEnumerable<MarketListing> listings, bool hq, uint ceiling, uint? npcPrice)
    {
        var worlds = new HashSet<int>();
        var stacks = new Dictionary<int, List<(uint, ulong)>>();
        foreach (var l in listings.Where(l => l.Hq == hq && l.WorldID is > 0 && l.Quantity > 0 && l.PricePerUnit > 0))
        {
            var world = l.WorldID!.Value;
            worlds.Add(world);
            if (ceiling > 0 && l.PricePerUnit > ceiling) continue;
            var total = (ulong)decimal.Round((decimal)l.Quantity * l.PricePerUnit * (1 + ShoppingScan.EstimatedTax));
            if (npcPrice is { } npc and > 0 && total >= (ulong)npc * (ulong)l.Quantity) continue;
            (stacks.TryGetValue(world, out var list) ? list : stacks[world] = []).Add(((uint)l.Quantity, total));
        }
        return new(worlds, stacks.ToDictionary(p => p.Key, p => (IReadOnlyList<(uint Quantity, ulong Total)>)p.Value));
    }
}

/// <summary>
/// Reads data-centre listings and works out where each entry is cheapest (D-074). Advisory only: it plans nothing and
/// buys nothing, and every purchase is still re-verified against the live board. The fill uses <see cref="BuyingPlan"/>
/// itself, so a scan cannot predict a purchase the run would not actually make.
/// </summary>
public static class ShoppingScan
{
    /// <summary>Market tax is 5% in most towns; Universalis does not carry it, so totals here are estimates.</summary>
    public const decimal EstimatedTax = 0.05m;

    /// <param name="auto">
    /// The worked-out limits for an Auto entry (D-094), from the same snapshot; null leaves an Auto entry unbuyable,
    /// as the run would.
    /// </param>
    /// <param name="npcPrice">
    /// A reachable NPC's price when the player has not opted in to buying vendor items on the board: the fill obeys it
    /// exactly as the run does (D-093, D-104), so a scan never plans a listing the run would refuse.
    /// </param>
    public static ItemScan Scan(BuyItem item, int wanted, MarketSnapshot snapshot, uint runBudget, int homeWorldId,
        (uint Ceiling, uint Budget)? auto = null, string? autoReason = null, uint? npcPrice = null)
    {
        if (item.SkipReason() is { } skip) return new(item, wanted, [], null, skip);
        if (wanted <= 0) return new(item, wanted, [], null, "Already satisfied.");
        if (item.Limits == LimitMode.Auto && auto == null)
            return new(item, wanted, [], null, autoReason ?? "No automatic limit could be worked out.");
        var listings = snapshot.Data.Listings ?? [];
        if (listings.Length == 0) return new(item, wanted, [], null, "Universalis has no listings for this item.");
        if (listings.Any(l => l.WorldID is null or <= 0))
            return new(item, wanted, [], null, "Universalis returned listings without a world; scan at data-centre scope.");

        var offers = new List<WorldOffer>();
        foreach (var world in listings.GroupBy(l => l.WorldID!.Value))
        {
            var offer = Fill(item, wanted, world.Key, world, runBudget, auto, npcPrice);
            if (offer.Units > 0) offers.Add(offer);
        }
        var ordered = offers.OrderBy(o => o.UnitCost).ThenByDescending(o => o.Units).ThenBy(o => o.WorldId).ToList();
        return new(item, wanted, ordered, ordered.FirstOrDefault(o => o.WorldId == homeWorldId),
            ordered.Count == 0 ? "No listing meets this entry's ceiling and budget." : null);
    }

    /// <summary>Walks the same choices the run would make, so the estimate matches the rules that will apply.</summary>
    private static WorldOffer Fill(BuyItem item, int wanted, int worldId, IEnumerable<MarketListing> listings, uint runBudget,
        (uint Ceiling, uint Budget)? auto, uint? npcPrice)
    {
        // Decimal before multiplying: a troll listing (20 at 999,999,999) overflows int and sank the whole scan (A-001).
        // Its tax is clamped to fit: a stack whose tax needs the clamp costs over 85 billion, past any possible budget.
        var rows = listings.Where(l => l.Hq == item.Hq && l is { Quantity: > 0, PricePerUnit: > 0 })
            .Select((l, index) => new BuyListing((ulong)index + 1, 1, item.ItemId, l.Hq, (uint)l.Quantity,
                (uint)l.PricePerUnit, (uint)Math.Min(decimal.Round((decimal)l.Quantity * l.PricePerUnit * EstimatedTax),
                    uint.MaxValue), false))
            .ToArray();
        var plan = new BuyingPlan(runBudget);
        if (auto is { } limits) plan.AutoLimits[item.Id] = limits;
        if (npcPrice is { } npc and > 0) plan.VendorPrices[item.Id] = (npc, "an NPC");
        var units = 0;
        var total = 0ul;
        var cheapest = 0;
        // Bounded: every pass reserves a listing, and a listing is never offered twice.
        for (var pass = 0; pass < rows.Length; pass++)
        {
            var remaining = wanted - units;
            if (remaining <= 0) break;
            if (plan.Choose(item, rows, uint.MaxValue, 35, remaining) is not { } choice) break;
            plan.Reserve(item, choice, uint.MaxValue, 35, remaining);
            if (cheapest == 0) cheapest = (int)choice.UnitPrice;
            units += (int)choice.Quantity;
            total += choice.Total;
        }
        return new(worldId, units, total, cheapest);
    }
}
