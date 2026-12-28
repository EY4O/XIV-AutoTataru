using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Pricing;

public sealed record LiveMarketQuote(uint ItemId, bool Hq, string World, DateTimeOffset CapturedAt,
    MarketListing[] Listings, MarketSale[] History, string[] OwnRetainerIds);
/// <summary><see cref="High"/> bounds own-listing protection: the larger of the +20% edge and the chosen price.</summary>
/// <see cref="LowestAsk"/> is the lowest credible competing (non-own) ask, if any.
/// <see cref="Floor"/> is the lowest price this result could have chosen, and <see cref="FloorSource"/> says what set it.
public sealed record LivePriceResult(uint? Price, string Reason, decimal Low = 0, decimal High = 0, decimal? LowestAsk = null,
    uint? Floor = null, string? FloorSource = null);

/// <summary>
/// Completed sales set a fair-value reference and a lower bound (median − 20%). Asks below that bound are treated as
/// dumps/bait and ignored; every other ask is real competition, so the lowest is undercut even above the reference
/// (user decision 2026-09-21, D-035), up to reference + MaxAboveReferencePercent and the item's MaxPrice (D-036).
/// </summary>
public static class LiveSellingPrice
{
    /// <summary>Sales that must agree before an entry with no typed minimum is priced (D-122), as for buy limits (D-094).</summary>
    public const int AutomaticMinimumSales = 3;

    /// <summary>The market tax assumed when a listing is compared with what an NPC pays, as in AutoLimits.</summary>
    public const decimal MarketTax = 0.05m;

    /// <summary>How the two automatic-minimum skips begin, so a run can gather them into one chat line.</summary>
    public const string NeedsSales = "Automatic minimum needs";
    public const string NpcPaysMore = "An NPC pays";

    /// <summary>
    /// What an NPC pays for one unit: the item's vendor sell price (Lumina Item.PriceLow), and 10% more, rounded up,
    /// for HQ. The HQ rule is from play, not from a sheet: confirm it in a vendor's sell window (M18c checklist).
    /// </summary>
    public static uint NpcPays(uint vendorSellPrice, bool hq) =>
        hq ? (uint)Math.Min(decimal.Ceiling(vendorSellPrice * 1.1m), uint.MaxValue) : vendorSellPrice;

    /// <summary>The lowest listing price that still leaves as much gil after tax as selling to an NPC; 0 when no NPC buys it.</summary>
    public static uint NpcFloor(uint vendorSellPrice, bool hq) => vendorSellPrice == 0 ? 0
        : (uint)Math.Min(decimal.Ceiling(NpcPays(vendorSellPrice, hq) / (1 - MarketTax)), 999_999_999);

    /// <param name="homeWorld">The world being sold on: the live quote and any Universalis fallback must both be from it (M15).</param>
    /// <param name="vendorSellPrice">
    /// What an NPC pays for the NQ item, or 0 when none buys it. Only an entry with no typed minimum uses it (D-122).
    /// </param>
    public static LivePriceResult Calculate(SellItem item, SellingSettings settings, bool hq,
        LiveMarketQuote quote, MarketSnapshot? fallback, string homeWorld, DateTimeOffset now, uint vendorSellPrice = 0)
    {
        LivePriceResult Skip(string reason) => new(null, reason);
        if (item.SkipReason(settings.AutomaticMinPrice) is { } invalid) return Skip(invalid);
        // No typed minimum (D-122): the run works the floor out, from stricter evidence than a typed floor needs.
        var automatic = item.MinPrice == null;
        var strategy = item.Strategy == PricingStrategy.GlobalDefault ? settings.DefaultStrategy : item.Strategy;
        var undercut = item.UndercutOverride ?? settings.DefaultUndercut;
        if (!Enum.IsDefined(item.Quality) || strategy is not (PricingStrategy.HistoryBand or PricingStrategy.IgnoreBulk) ||
            !Enum.IsDefined(undercut.Mode) || undercut.Validate().Any() || settings.Validate().Count != 0)
            return Skip("Invalid selling settings.");
        if (quote.ItemId != item.ItemId || quote.Hq != hq || string.IsNullOrEmpty(homeWorld) || quote.World != homeWorld ||
            item.Quality == ItemQuality.HqOnly && !hq || item.Quality == ItemQuality.NqOnly && hq)
            return Skip("Live comparison item, quality or world does not match.");
        if (quote.CapturedAt < now.AddMinutes(-5) || quote.CapturedAt > now.AddSeconds(5))
            return Skip("Live comparison expired; compare again before selling.");

        decimal[] Valid(IEnumerable<MarketSale> rows, bool quality) => rows
            .Where(s => s.Hq == quality && s.PricePerUnit is > 0 and <= 999_999_999 && s.Quantity > 0 &&
                s.Timestamp >= now.AddDays(-30).ToUnixTimeSeconds() && s.Timestamp <= now.AddSeconds(5).ToUnixTimeSeconds())
            .OrderByDescending(s => s.Timestamp).Take(settings.HistorySampleSize).Select(s => (decimal)s.PricePerUnit).ToArray();
        var remoteUsable = fallback != null && fallback.World == homeWorld && fallback.Data.ItemID == item.ItemId &&
            fallback.FetchedAt >= now.AddMinutes(-5) && fallback.FetchedAt <= now.AddSeconds(5);
        (decimal? Reference, string Source, decimal[] Native, decimal[] Remote) Resolve(bool quality)
        {
            var native = Valid(quote.History, quality);
            var remote = remoteUsable ? Valid(fallback!.Data.RecentHistory ?? [], quality) : [];
            var (nativeReference, nativeKept) = Reference(native);
            var (remoteReference, remoteKept) = Reference(remote);
            // With no typed minimum the reference is the floor's only evidence, so one source must hold three sales
            // that agree: the game's history first, then Universalis. Fewer gives no reference and the item is skipped.
            if (automatic)
                return nativeKept >= AutomaticMinimumSales ? (nativeReference, "in-game history", native, remote)
                    : remoteKept >= AutomaticMinimumSales ? (remoteReference, "Universalis history", native, remote)
                    : (null, "", native, remote);
            // Sparse native evidence cannot overrule a corroborated remote history cluster.
            if (nativeReference == null || native.Length < 3 && remote.Length >= 3 && remoteReference is { } corroborated &&
                Math.Abs(nativeReference.Value - corroborated) > corroborated * .20m)
                return (remoteReference, "Universalis history", native, remote);
            return (nativeReference, "in-game history", native, remote);
        }
        var (reference, source, native, remote) = Resolve(hq);
        // User decision (D-037): an NQ item without NQ sales takes its reference from HQ sales. NQ asks remain the
        // competition. HQ never falls back to NQ history, which would underprice it.
        if (reference == null && !hq && Resolve(true) is { Reference: not null } hqHistory)
        {
            (reference, native, remote) = (hqHistory.Reference, hqHistory.Native, hqHistory.Remote);
            source = "HQ " + hqHistory.Source + " (no NQ sales)";
        }
        if (reference is not { } median)
            return Skip(automatic
                ? $"{NeedsSales} {AutomaticMinimumSales} recent sales that agree; found {native.Length} in game and " +
                  $"{remote.Length} on Universalis within 30 days{(hq ? "" : " (HQ sales were checked too)")}. " +
                  "Type a minimum price to sell this item."
                : "No credible sales within 30 days in game or Universalis (NQ also checks HQ); asking prices alone cannot establish fair value.");
        var low = Math.Max(1, median * .80m);
        var high = Math.Min(999_999_999, median * 1.20m);
        decimal lowerLimit;
        string floorSource;
        if (item.MinPrice is { } typed)
        {
            lowerLimit = Math.Max(decimal.Ceiling(low), typed);
            floorSource = lowerLimit == typed ? "your minimum price" : "history lower bound";
        }
        else
        {
            // The automatic floor is the history lower bound, and never less than an NPC leaves after tax. When even the
            // reference is under that, a listing would only fill a slot: say so and leave the item for the NPC.
            var npcFloor = NpcFloor(vendorSellPrice, hq);
            if (median < npcFloor)
                return Skip($"{NpcPaysMore} {NpcPays(vendorSellPrice, hq):N0} gil, more than the market leaves after tax " +
                    $"(recent sales are around {median:N0}); not listed. Type a minimum price to list it anyway.");
            lowerLimit = Math.Max(decimal.Ceiling(low), npcFloor);
            floorSource = npcFloor > decimal.Ceiling(low)
                ? $"automatic: the NPC price {NpcPays(vendorSellPrice, hq):N0} plus tax" : "automatic: reference -20%";
        }
        var marginCap = Math.Min(999_999_999, decimal.Floor(median * (1 + settings.MaxAboveReferencePercent / 100m)));
        decimal upperLimit = Math.Min(marginCap, item.MaxPrice ?? 999_999_999u);
        if (lowerLimit > upperLimit) return Skip("Floor is above the allowed ceiling (max price or reference margin).");
        // An NQ listing also competes with HQ asks: HQ at or below our price makes NQ unsellable (19:35: HQ 3,189 vs
        // NQ 3,194, D-038). HQ listings compete only with HQ asks.
        var sameQuality = quote.Listings.Where(l => (l.Hq == hq || !hq) && l.Quantity > 0 && l.PricePerUnit > 0).ToArray();
        var notOwn = sameQuality.Where(l => !settings.DontUndercutOwnListings || !quote.OwnRetainerIds.Contains(l.RetainerID)).ToArray();
        var eligible = notOwn.Where(l =>
            strategy != PricingStrategy.IgnoreBulk || l.Quantity <= (long)item.ListingStackSize * PricingEngine.BulkMultiplier).ToArray();
        if (settings.DontUndercutOwnListings && eligible.Any(l => string.IsNullOrEmpty(l.RetainerID)))
            return Skip("Live listing ownership is missing.");
        var credible = eligible.Where(l => l.PricePerUnit >= low).ToArray();
        var lowest = credible.Select(l => (int?)l.PricePerUnit).Min();
        var target = lowest is { } price ? price - (undercut.Mode == UndercutMode.Percent
            ? price * undercut.Amount / 100 : undercut.Amount) : median;
        var chosen = (uint)Math.Clamp(decimal.Floor(target), lowerLimit, upperLimit);
        return new(chosen, $"{source}: reference {median:N0}, range {low:N0}–{high:N0} (±20%); " +
            $"{native.Length} eligible in-game sales, {remote.Length} Universalis sales; " +
            $"asks: {quote.Listings.Length} captured{(hq ? "" : $" ({sameQuality.Count(l => l.Hq)} HQ, competing)")}, " +
            $"{quote.Listings.Length - sameQuality.Length} other quality excluded, " +
            $"{sameQuality.Length - notOwn.Length} own, {notOwn.Length - eligible.Length} bulk, " +
            $"{eligible.Length - credible.Length} below-range ignored; " +
            (lowest is { } ask ? $"lowest credible ask {ask:N0}{(credible.Any(l => l.PricePerUnit == ask && l.Hq) && !hq ? " HQ" : "")}{(ask > high ? " (above +20%, still undercut)" : "")}, undercut {undercut}; "
                : "no credible competing ask; use history reference; ") +
            (decimal.Floor(target) < lowerLimit ? $"raised to {lowerLimit:N0} ({(lowerLimit == item.MinPrice ? "min price" : automatic ? "automatic minimum" : "history lower bound")}); " : "") +
            (target > upperLimit ? $"capped at {upperLimit:N0} ({(upperLimit == marginCap ? $"reference +{settings.MaxAboveReferencePercent}%" : "max price")}); " : "") +
            $"floor {lowerLimit:N0} ({floorSource}); " +
            $"{chosen:N0} gil/unit.", low, Math.Max(decimal.Floor(high), chosen), lowest, (uint)lowerLimit, floorSource);
    }

    /// <summary>
    /// Lowest ask not from our own retainers, for display (D-044). NQ also counts HQ asks (D-038). No range filters:
    /// the Retainers tab shows where a listing stands against the actual cheapest competitor.
    /// </summary>
    public static int? LowestCompetingAsk(LiveMarketQuote quote, bool hq) => quote.Listings
        .Where(l => (l.Hq == hq || !hq) && l.Quantity > 0 && l.PricePerUnit > 0 &&
            (l.RetainerID == null || !quote.OwnRetainerIds.Contains(l.RetainerID)))
        .Select(l => (int?)l.PricePerUnit).Min();

    /// <summary>The filtered median, and how many sales it kept: the count an automatic minimum is judged by (D-122).</summary>
    private static (decimal? Value, int Kept) Reference(decimal[] prices)
    {
        if (prices.Length == 0) return (null, 0);
        var sorted = prices.Order().ToArray();
        decimal Median(decimal[] values) => (values[(values.Length - 1) / 2] + values[values.Length / 2]) / 2;
        if (sorted.Length == 2 && sorted[1] > sorted[0] * 1.5m) return (null, 0);
        var median = Median(sorted);
        var mad = Median(sorted.Select(p => Math.Abs(p - median)).Order().ToArray());
        var tolerance = Math.Max(median * .20m, mad * 3);
        var retained = sorted.Where(p => Math.Abs(p - median) <= tolerance).ToArray();
        return retained.Length == 0 ? (null, 0) : (Median(retained), retained.Length);
    }
}
