using MarketPilot.Core.Config;

namespace MarketPilot.Core.Tasks;

/// <param name="Items">Entries to buy at this world, with the offer that put them here.</param>
public sealed record RouteStop(int WorldId, IReadOnlyList<(BuyItem Item, WorldOffer Offer)> Items)
{
    public ulong EstimatedSpend => Items.Aggregate(0ul, (total, row) => total + row.Offer.Total);
}

/// <param name="Skipped">Worlds left out because their saving did not justify the trip, and by how much they missed.</param>
/// <param name="Uncompared">
/// Entries bought on another world that this world has nothing of within their limits: they have no saving to measure,
/// so they are left out of <see cref="EstimatedSaving"/> rather than counted as zero (D-099).
/// </param>
/// <param name="Unticked">
/// Entries whose cheapest world is not one of the worlds allowed in Settings > Buying, with that world: bought
/// somewhere dearer, or left out when no allowed world offers them (D-104). Empty when every world is allowed.
/// </param>
/// <param name="LeftOut">Of <paramref name="Unticked"/>, the entries no allowed world offers within their limits.</param>
public sealed record ShoppingRoute(int HomeWorldId, IReadOnlyList<RouteStop> Stops, long EstimatedSaving,
    IReadOnlyList<(int WorldId, long Saving)> Skipped, string? Note, IReadOnlyList<string>? Uncompared = null,
    IReadOnlyList<(string Item, int CheapestWorldId)>? Unticked = null, IReadOnlyList<string>? LeftOut = null)
{
    public ulong EstimatedSpend => Stops.Aggregate(0ul, (total, stop) => total + stop.EstimatedSpend);
    public bool Travels => Stops.Any(s => s.WorldId != HomeWorldId);

    /// <summary>The saving in words: a figure only where there is something here to compare against (D-099).</summary>
    public string SavingSummary()
    {
        var missing = Uncompared ?? [];
        if (missing.Count == 0) return $"saving around {EstimatedSaving:N0} against buying everything here";
        var names = string.Join(", ", missing);
        var verb = missing.Count == 1 ? "is" : "are";
        var travelled = Stops.Where(s => s.WorldId != HomeWorldId).SelectMany(s => s.Items)
            .Select(r => r.Item.Name).Distinct().Count();
        return travelled == missing.Count
            ? $"no saving figure: {names} {verb} not available here within limits, so there is nothing to compare against"
            : $"saving around {EstimatedSaving:N0} against buying here, not counting {names}, which {verb} not available here within limits";
    }
}

/// <summary>
/// Turns a price scan into a route: where each entry is cheapest, minus the worlds not worth the trip (D-075). It is
/// a proposal — the user approves it before anything moves, and every purchase is still decided at the live board.
/// </summary>
public static class ShoppingRoutePlanner
{
    public static ShoppingRoute Build(IReadOnlyList<ItemScan> scans, int homeWorldId, long minSavingPerWorld,
        IReadOnlyCollection<int> allowedWorlds)
    {
        var groups = new Dictionary<int, List<(BuyItem Item, WorldOffer Offer)>>();
        var savings = new Dictionary<int, long>();
        // What the allowed worlds cost: the route must say so rather than call a narrower search the cheapest (D-104).
        var unticked = new List<(string, int)>();
        var leftOut = new List<string>();
        foreach (var scan in scans)
        {
            // Offers are ordered cheapest first; the home world is always allowed, since going nowhere is free.
            var offer = scan.Offers.FirstOrDefault(o =>
                o.WorldId == homeWorldId || allowedWorlds.Count == 0 || allowedWorlds.Contains(o.WorldId));
            if (scan.Best is { } best && (offer == null || best.UnitCost < offer.UnitCost))
                unticked.Add((scan.Item.Name, best.WorldId));
            if (offer == null)
            {
                if (scan.Best != null) leftOut.Add(scan.Item.Name);
                continue;
            }
            Add(offer.WorldId, scan.Item, offer);
            if (offer.WorldId != homeWorldId && scan.Home is { } home)
                savings[offer.WorldId] = savings.GetValueOrDefault(offer.WorldId) +
                    (long)(home.UnitCost * offer.Units) - (long)offer.Total;
        }

        // A hop has to earn its place: anything under the threshold falls back to this world when it can.
        var skipped = new List<(int, long)>();
        foreach (var world in groups.Keys.Where(w => w != homeWorldId).ToArray())
        {
            var saving = savings.GetValueOrDefault(world);
            if (saving >= minSavingPerWorld) continue;
            // An entry this world is the only source for has no saving to measure: dropping the stop would leave it
            // unbuyable (D-076 — Grade 8 Dark Matter was skipped for "saves only 0" when it is not sold at home).
            if (groups[world].Any(row => scans.FirstOrDefault(s => s.Item.Id == row.Item.Id)?.Home == null)) continue;
            skipped.Add((world, saving));
            foreach (var (item, _) in groups[world])
            {
                var home = scans.FirstOrDefault(s => s.Item.Id == item.Id)?.Home;
                if (home != null) Add(homeWorldId, item, home);
            }
            groups.Remove(world);
            savings.Remove(world);
        }

        var stops = new List<RouteStop>();
        if (groups.TryGetValue(homeWorldId, out var here)) stops.Add(new(homeWorldId, here));
        stops.AddRange(groups.Where(g => g.Key != homeWorldId)
            .OrderByDescending(g => savings.GetValueOrDefault(g.Key)).ThenBy(g => g.Key)
            .Select(g => new RouteStop(g.Key, g.Value)));

        var note = stops.Count == 0
                ? unticked.Count == 0 ? "Nothing to buy: no world offers these entries within their limits."
                : "Nothing to buy on the worlds ticked in Settings > Buying."
            : stops.All(s => s.WorldId == homeWorldId)
                ? unticked.Count == 0 ? "Everything is cheapest here; no travel needed."
                : "No travel needed among the worlds ticked in Settings > Buying."
            : null;
        var uncompared = stops.Where(s => s.WorldId != homeWorldId).SelectMany(s => s.Items)
            .Where(row => scans.FirstOrDefault(s => s.Item.Id == row.Item.Id)?.Home == null)
            .Select(row => row.Item.Name).Distinct().ToList();
        return new(homeWorldId, stops, savings.Values.Sum(), skipped, note, uncompared, unticked, leftOut);

        void Add(int world, BuyItem item, WorldOffer offer)
        {
            if (!groups.TryGetValue(world, out var list)) groups[world] = list = [];
            var existing = list.FindIndex(row => row.Item.Id == item.Id);
            if (existing >= 0) list[existing] = (item, offer); else list.Add((item, offer));
        }
    }
}
