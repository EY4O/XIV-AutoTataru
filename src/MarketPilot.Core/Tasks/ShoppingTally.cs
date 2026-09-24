namespace MarketPilot.Core.Tasks;

/// <summary>
/// What buying everything still wanted would cost on the route's worlds, with the run budget set aside (user request
/// 2026-09-24, D-119). Each entry keeps its own ceiling, item budget and NPC price; only the run budget, the number this
/// helps choose, is left out. An estimate: tax is estimated, and the live board decides every purchase.
/// </summary>
/// <param name="Needed">Gil including estimated tax to buy each route entry in full, or as far as its own limits allow.</param>
/// <param name="Short">
/// Entries their route world cannot fill even with no run budget: too few listings within their limits, or stacks too
/// large for what is left without overshoot.
/// </param>
public sealed record ShoppingTally(ulong Needed, IReadOnlyList<string> Short)
{
    /// <summary>A run budget that covers <see cref="Needed"/>, rounded up to the next 1,000 gil.</summary>
    public uint SuggestedBudget => (uint)Math.Min(uint.MaxValue, (Needed + 999) / 1_000 * 1_000);

    /// <param name="full">
    /// The route's scans made again from the same snapshots without the run budget (<see cref="ShoppingScan.Scan"/> with
    /// <see cref="uint.MaxValue"/>). The route's own offers stop at the run budget, so they cannot say what finishing costs.
    /// </param>
    public static ShoppingTally Build(ShoppingRoute route, IReadOnlyList<ItemScan> full)
    {
        var needed = 0ul;
        var shortOf = new List<string>();
        foreach (var stop in route.Stops)
            foreach (var (item, _) in stop.Items)
            {
                // An approved route buys each entry only on its stop's world, so that world's offer is the cost.
                var scan = full.FirstOrDefault(s => s.Item.Id == item.Id);
                if (scan?.Offers.FirstOrDefault(o => o.WorldId == stop.WorldId) is not { } offer)
                {
                    shortOf.Add(item.Name);
                    continue;
                }
                needed += offer.Total;
                if (offer.Units < scan.Wanted) shortOf.Add(item.Name);
            }
        return new(needed, shortOf);
    }
}
