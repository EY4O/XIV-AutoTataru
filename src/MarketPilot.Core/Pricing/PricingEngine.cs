using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Pricing;

public sealed record PricingInputs(uint ItemId, bool Hq, string World, DateTimeOffset FetchedAt,
    long LastUploadTime, PricingStrategy Strategy, UndercutMode UndercutMode, decimal UndercutAmount,
    uint? MinPrice, uint? MaxPrice, int StackSize, int HistorySampleSize, bool ExcludeOwnListings,
    string[]? OwnRetainerIds, MarketListing[] Listings, MarketSale[] Sales);

public sealed record PricingResult(uint? Price, string Reason, PricingInputs Inputs,
    decimal? Median = null, decimal? Mad = null, decimal? BandLow = null, decimal? BandHigh = null,
    int? LowestListing = null, decimal? Target = null);

public static class PricingEngine
{
    public const decimal BandMultiplier = 2;
    public const int BulkMultiplier = 5;

    /// <summary>Pure unit-gil recommendation. Exact quality only; no game state or network access.</summary>
    public static PricingResult Calculate(SellItem item, SellingSettings settings, bool hq,
        MarketSnapshot market, IReadOnlySet<string>? ownRetainerIds = null)
    {
        var strategy = item.Strategy == PricingStrategy.GlobalDefault ? settings.DefaultStrategy : item.Strategy;
        var undercut = item.UndercutOverride ?? settings.DefaultUndercut;
        var inputs = new PricingInputs(item.ItemId, hq, market.World, market.FetchedAt, market.Data.LastUploadTime,
            strategy, undercut.Mode, undercut.Amount, item.MinPrice, item.MaxPrice, item.ListingStackSize,
            settings.HistorySampleSize, settings.DontUndercutOwnListings, ownRetainerIds?.ToArray(),
            market.Data.Listings?.ToArray() ?? [], market.Data.RecentHistory?.ToArray() ?? []);
        PricingResult Skip(string reason) => new(null, reason, inputs);
        if (item.SkipReason(settings.AutomaticMinPrice) is { } skip) return Skip(skip);
        if (settings.HistorySampleSize is < 3 or > 200 ||
            strategy is not (PricingStrategy.HistoryBand or PricingStrategy.IgnoreBulk) ||
            !Enum.IsDefined(undercut.Mode) || undercut.Validate().Any()) return Skip("Invalid pricing settings.");
        if (!Enum.IsDefined(item.Quality) || (item.Quality == ItemQuality.HqOnly && !hq) ||
            (item.Quality == ItemQuality.NqOnly && hq)) return Skip("Item quality does not match the sell entry.");
        if (market.Data.ItemID != item.ItemId) return Skip("Market data item ID does not match.");

        var sales = inputs.Sales.Where(s => s.Hq == hq && s.PricePerUnit > 0 && s.Quantity > 0 && s.Timestamp > 0)
            .OrderByDescending(s => s.Timestamp).Take(settings.HistorySampleSize).ToArray();
        if (sales.Length < 3) return Skip("Fewer than 3 valid matching-quality sales; no reliable history band.");
        var median = Median(sales.Select(s => (decimal)s.PricePerUnit));
        var mad = Median(sales.Select(s => Math.Abs(s.PricePerUnit - median)));
        var low = Math.Max(1, median - BandMultiplier * mad);
        var high = median + BandMultiplier * mad;
        var listings = inputs.Listings.Where(l => l.Hq == hq && l.PricePerUnit > 0 && l.Quantity > 0)
            .Where(l => !settings.DontUndercutOwnListings || l.RetainerID == null || ownRetainerIds?.Contains(l.RetainerID) != true)
            .Where(l => strategy != PricingStrategy.IgnoreBulk || l.Quantity <= (long)item.ListingStackSize * BulkMultiplier);
        var lowest = listings.Select(l => (int?)l.PricePerUnit).Min();
        var target = lowest is { } price
            ? price - (undercut.Mode == UndercutMode.Percent ? price * undercut.Amount / 100 : undercut.Amount)
            : median;
        var bandPrice = Math.Clamp(target, low, high);
        // No typed minimum (D-122): this suggestion's floor is the band's lower bound. Selling itself takes its floor
        // from the live comparison (LiveSellingPrice), never from here.
        var floor = item.MinPrice ?? (uint)Math.Min(decimal.Ceiling(low), uint.MaxValue);
        if (item.MaxPrice is { } max && floor > max) return Skip("The automatic minimum is above the maximum price.");
        var chosen = (uint)Math.Clamp(decimal.Floor(bandPrice), floor, item.MaxPrice ?? uint.MaxValue);
        var reason = $"{strategy}: {(lowest.HasValue ? $"lowest {lowest}, undercut {undercut}" : "no competing listings; use median")}; " +
            $"{sales.Length} sales, median {median:0.##}, MAD {mad:0.##}, band [{low:0.##}, {high:0.##}]; " +
            $"target {target:0.##}, floor {floor}{(item.MinPrice == null ? " (automatic)" : "")}, " +
            $"ceiling {item.MaxPrice?.ToString() ?? "none"}; {chosen} gil/unit.";
        if (settings.DontUndercutOwnListings && ownRetainerIds == null)
            reason += " Own retainers unavailable; ownership filter not applied (debug only).";
        return new(chosen, reason, inputs, median, mad, low, high, lowest, target);
    }

    private static decimal Median(IEnumerable<decimal> values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 0 ? (sorted[middle - 1] + sorted[middle]) / 2 : sorted[middle];
    }
}
