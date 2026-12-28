using MarketPilot.Core.Config;

namespace MarketPilot.Core.Tasks;

public sealed record BuyListing(ulong ListingId, ulong RetainerId, uint ItemId, bool Hq, uint Quantity,
    uint UnitPrice, uint Tax, bool Mannequin)
{
    public ulong Total => (ulong)Quantity * UnitPrice + Tax;
}

/// <summary>Run ledger reserves spend before submission and never hands back an uncertain purchase.</summary>
public sealed class BuyingPlan(uint budget)
{
    public ulong Spent { get; private set; }

    /// <summary>Gil still available under the run budget.</summary>
    public ulong Left => budget > Spent ? budget - Spent : 0;

    /// <summary>
    /// User decision (D-101): the stack that completes an entry's order may go past the run budget, once per run. Every
    /// other limit still applies; only the run budget gives way, and only for a stack that finishes the order.
    /// </summary>
    public bool AllowFinalStackOverrun { get; set; }

    /// <summary>How far past the run budget the one completing stack went, or 0.</summary>
    public ulong Overrun { get; private set; }

    /// <summary>The one run-budget overrun has not been used yet.</summary>
    public bool FinalStackAvailable => AllowFinalStackOverrun && Overrun == 0;

    /// <remarks>
    /// The overrun needs a limit of the entry's own, a ceiling or an item budget (D-108): with neither, the run budget is
    /// the only guardrail left, and giving it way would let one troll stack that finishes the order take every gil held.
    /// </remarks>
    private bool FitsRunBudget(BuyItem item, BuyListing listing, int remaining) => Spent + listing.Total <= budget ||
        FinalStackAvailable && listing.Quantity >= remaining && HasOwnLimit(item);

    private bool HasOwnLimit(BuyItem item) => Ceiling(item) is > 0 || Budget(item) is > 0;

    private readonly Dictionary<Guid, (uint Quantity, ulong Spent)> bought = [];

    /// <summary>
    /// What a reachable NPC charges per unit, by entry id (D-093). The user's rule is to buy from an NPC whenever it is
    /// cheaper, so a listing only qualifies when its tax-inclusive cost per unit is below this.
    /// </summary>
    public Dictionary<Guid, (uint Price, string Who)> VendorPrices { get; } = [];

    private bool BeatsVendor(BuyItem item, BuyListing listing) =>
        !VendorPrices.TryGetValue(item.Id, out var npc) || listing.Total < (ulong)npc.Price * listing.Quantity;

    /// <summary>Worked-out limits for Auto entries, by entry id (D-094). An Auto entry without one buys nothing.</summary>
    public Dictionary<Guid, (uint Ceiling, uint Budget)> AutoLimits { get; } = [];

    /// <summary>The gil/unit ceiling in force: 0 means none (Manual only); null means an Auto entry with no limit yet.</summary>
    public uint? Ceiling(BuyItem item) => item.Limits == LimitMode.Manual ? item.MaxUnitPrice
        : AutoLimits.TryGetValue(item.Id, out var auto) ? Tasks.AutoLimits.Capped(auto.Ceiling, item.MaxUnitPrice) : null;

    /// <summary>The item budget in force: 0 means none (Manual only); null means an Auto entry with no limit yet.</summary>
    public uint? Budget(BuyItem item) => item.Limits == LimitMode.Manual ? item.MaxSpend
        : AutoLimits.TryGetValue(item.Id, out var auto) ? Tasks.AutoLimits.Capped(auto.Budget, item.MaxSpend) : null;
    private readonly HashSet<ulong> submitted = [];
    public uint Quantity(BuyItem item) => bought.GetValueOrDefault(item.Id).Quantity;

    /// <summary>Units this entry still wants from this run alone, ignoring anything already held.</summary>
    public int RemainingThisRun(BuyItem item) => item.Quantity - (int)Quantity(item);

    /// <param name="remaining">
    /// Units still wanted: the entry's quantity less what this run bought, or less what is held when the entry keeps a
    /// stock level (D-062). Whole stacks only, so a listing must fit inside it.
    /// </param>
    public BuyListing? Choose(BuyItem item, IEnumerable<BuyListing> listings, uint gil, uint freeSlots, int? remaining = null)
    {
        var want = remaining ?? RemainingThisRun(item);
        // Cheapest tax-inclusive unit cost wins (D-066), but rounded to whole gil: a fraction of a gil is not a real
        // price difference, and chasing one made a run take a 9-stack it could not finish with and then overshoot by
        // 75 (D-072). Within a price tier, fill the order: the largest stack that fits, else the smallest that does not.
        return listings.Where(l => Eligible(item, l, gil, freeSlots, want))
            .OrderBy(l => Math.Round((decimal)l.Total / l.Quantity, MidpointRounding.AwayFromZero))
            .ThenBy(l => l.Quantity <= want ? 0 : 1)
            .ThenByDescending(l => l.Quantity <= want ? l.Quantity : 0)
            .ThenBy(l => l.Quantity)
            .ThenBy(l => l.Total).ThenBy(l => l.ListingId).FirstOrDefault();
    }

    private bool Eligible(BuyItem item, BuyListing listing, uint gil, uint freeSlots, int remaining)
    {
        var prior = bought.GetValueOrDefault(item.Id);
        // A zero ceiling or item budget means "no limit of its own"; the run budget below always applies. An Auto entry
        // with no worked-out limit has no ceiling at all and buys nothing (D-094).
        if (Ceiling(item) is not { } ceiling || Budget(item) is not { } itemBudget) return false;
        return item.Enabled && item.ItemId != 0 && item.Quantity > 0 && remaining > 0 &&
            listing.ItemId == item.ItemId && listing.Hq == item.Hq && !listing.Mannequin && listing.ListingId != 0 &&
            listing.RetainerId != 0 && !submitted.Contains(listing.ListingId) && listing.Quantity > 0 && listing.UnitPrice > 0 &&
            listing.Quantity <= item.OvershootLimit(remaining) &&
            (ceiling == 0 || listing.UnitPrice <= ceiling) && BeatsVendor(item, listing) &&
            (itemBudget == 0 || prior.Spent + listing.Total <= itemBudget) &&
            FitsRunBudget(item, listing, remaining) && listing.Total <= gil && freeSlots > 0;
    }

    /// <summary>
    /// Why nothing was chosen, in numbers, so a skipped buy is answerable from the log instead of the market board
    /// (D-055). Reports the first binding constraint, walking the same filters <see cref="Eligible"/> applies.
    /// </summary>
    public string Explain(BuyItem item, IEnumerable<BuyListing> listings, uint gil, uint freeSlots, int? want = null)
    {
        var remaining = want ?? RemainingThisRun(item);
        var rows = listings.Where(l => l.ItemId == item.ItemId).ToArray();
        var usable = rows.Where(l => l.Hq == item.Hq && !l.Mannequin && l.Quantity > 0 && l.UnitPrice > 0 &&
            l.ListingId != 0 && l.RetainerId != 0 && !submitted.Contains(l.ListingId)).ToArray();
        var prior = bought.GetValueOrDefault(item.Id);
        var parts = new List<string> { $"{rows.Length} listings for this item" };
        if (rows.Length != usable.Length)
        {
            // Counted apart (D-097): a lumped figure hid that half of every board was being set aside as mannequin sales.
            var otherQuality = rows.Count(l => l.Hq != item.Hq);
            var onMannequin = rows.Count(l => l.Hq == item.Hq && l.Mannequin);
            var bought = rows.Count(l => l.Hq == item.Hq && !l.Mannequin && submitted.Contains(l.ListingId));
            var unusable = rows.Length - usable.Length - otherQuality - onMannequin - bought;
            parts.Add(string.Join(", ", new[]
            {
                otherQuality > 0 ? $"{otherQuality} of the other quality" : null,
                onMannequin > 0 ? $"{onMannequin} on a mannequin" : null,
                bought > 0 ? $"{bought} already bought this run" : null,
                unusable > 0 ? $"{unusable} incomplete" : null,
            }.Where(p => p != null)));
        }
        if (usable.Length == 0) return string.Join("; ", parts) + ".";

        parts.Add($"cheapest {usable.Min(l => l.UnitPrice):N0} gil/unit, smallest stack {usable.Min(l => l.Quantity):N0}");
        if (Ceiling(item) is not { } ceiling || Budget(item) is not { } itemBudget)
            return string.Join("; ", parts) + "; no automatic limit could be worked out for this item (see its " +
                "Auto limits line), so nothing is bought. Set a ceiling and budget yourself to buy it.";
        var auto = item.Limits == LimitMode.Auto ? " automatic" : "";
        var affordable = usable.Where(l => ceiling == 0 || l.UnitPrice <= ceiling).ToArray();
        if (affordable.Length == 0)
            return string.Join("; ", parts) + $"; none at or under the {ceiling:N0} gil/unit{auto} ceiling.";
        if (VendorPrices.TryGetValue(item.Id, out var npc))
        {
            affordable = affordable.Where(l => BeatsVendor(item, l)).ToArray();
            if (affordable.Length == 0)
                return string.Join("; ", parts) + $"; none cheaper than the {npc.Price:N0} gil/unit {npc.Who} charges, " +
                    "tax included. Buy it from the NPC yourself, or turn on Settings > Buying > Buy vendor items on " +
                    "the market board.";
        }
        var limit = item.OvershootLimit(remaining);
        var fitting = affordable.Where(l => l.Quantity <= limit).ToArray();
        if (fitting.Length == 0)
            return string.Join("; ", parts) +
                $"; whole stacks only, and the smallest at that price is {affordable.Min(l => l.Quantity):N0} units " +
                $"against a limit of {limit:N0} ({remaining:N0} still wanted). " +
                (item.AllowOvershoot ? "Raise the overshoot allowance to take a larger stack."
                    : "Allow overshoot on this entry to take a larger stack.");
        var cheapest = fitting.Min(l => l.Total);
        if (itemBudget > 0 && fitting.All(l => prior.Spent + l.Total > itemBudget))
            return string.Join("; ", parts) + $"; cheapest fitting stack costs {cheapest:N0} gil, over this item's {itemBudget:N0}{auto} budget.";
        if (fitting.All(l => !FitsRunBudget(item, l, remaining)))
            return string.Join("; ", parts) + $"; cheapest fitting stack costs {cheapest:N0} gil, over the {Left:N0} left in the run budget" +
                (!FinalStackAvailable ? "."
                    : !HasOwnLimit(item) ? ". A stack that completes the order may pass the run budget only when the " +
                        "entry has a price ceiling or budget of its own; this one has neither, so the run budget holds."
                    : $", and none of them completes the order ({remaining:N0} still wanted), the one case allowed past the run budget.");
        if (fitting.All(l => l.Total > gil)) return string.Join("; ", parts) + $"; cheapest fitting stack costs {cheapest:N0} gil, more than you hold.";
        if (freeSlots == 0) return string.Join("; ", parts) + "; no free bag slots.";
        return string.Join("; ", parts) + ".";
    }

    public void Reserve(BuyItem item, BuyListing listing, uint gil, uint freeSlots, int? remaining = null)
    {
        if (!Eligible(item, listing, gil, freeSlots, remaining ?? RemainingThisRun(item)))
            throw new InvalidOperationException("Purchase no longer meets limits.");
        var prior = bought.GetValueOrDefault(item.Id);
        var overrunBefore = Overrun;
        if (Spent + listing.Total > budget) Overrun = Spent + listing.Total - budget;
        submitted.Add(listing.ListingId); Spent += listing.Total;
        bought[item.Id] = (prior.Quantity + listing.Quantity, prior.Spent + listing.Total);
        last = (item.Id, listing, overrunBefore);
    }

    private (Guid Item, BuyListing Listing, ulong OverrunBefore)? last;

    /// <summary>
    /// Hands back the latest reservation, only for a purchase the game itself refused and that changed neither bags nor
    /// gil (<see cref="PurchaseVerdict.Refused"/>, D-131). The listing stays marked as tried, so it is not chosen again.
    /// An unknown outcome is never handed back.
    /// </summary>
    public void ReleaseRefused(BuyItem item, BuyListing listing)
    {
        if (last is not { } made || made.Item != item.Id || made.Listing != listing)
            throw new InvalidOperationException("Only the latest reservation can be handed back.");
        var prior = bought[item.Id];
        bought[item.Id] = (prior.Quantity - listing.Quantity, prior.Spent - listing.Total);
        Spent -= listing.Total;
        Overrun = made.OverrunBefore;
        last = null;
    }
}
