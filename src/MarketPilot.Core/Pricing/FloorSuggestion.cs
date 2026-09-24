using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Pricing;

public sealed record FloorSuggestion(uint? Price, string Reason)
{
    /// <param name="homeWorld">The world the item will be sold on; data from any other scope is refused (M15).</param>
    public static FloorSuggestion Calculate(uint itemId, bool hq, MarketSnapshot market, string homeWorld, DateTimeOffset now)
    {
        if (market.Data.ItemID != itemId || string.IsNullOrEmpty(homeWorld) || market.World != homeWorld ||
            market.Data.LastUploadTime <= 0 || market.Data.LastUploadTime > now.AddMinutes(5).ToUnixTimeMilliseconds() ||
            market.Data.LastUploadTime < now.AddHours(-24).ToUnixTimeMilliseconds())
            return new(null, "Missing, mismatched or older-than-24-hour market data.");
        var valid = market.Data.RecentHistory?.Where(s => s.Hq == hq && s.PricePerUnit > 0 && s.Quantity > 0 &&
            s.Timestamp > 0 && s.Timestamp <= now.AddMinutes(5).ToUnixTimeSeconds())
            .OrderByDescending(s => s.Timestamp).ToArray() ?? [];
        var recent = valid.Where(s => s.Timestamp >= now.AddDays(-7).ToUnixTimeSeconds()).ToArray();
        var recentCount = recent.Length;
        var days = 7;
        if (recentCount < 3)
        {
            days = 30;
            recent = valid.Where(s => s.Timestamp >= now.AddDays(-30).ToUnixTimeSeconds()).ToArray();
        }
        var quality = hq ? "HQ" : "NQ";
        var sample = $"{recentCount} valid {quality} sales within 7 days" +
            (days == 30 ? $"; {recent.Length} within 30 days (expanded lookback)" : "");
        if (recent.Length < 3)
            return new(null, $"{sample}. Need at least 3; minimum left unset. Returned history may include older sales.");
        var input = SellItem.CreateDefault(itemId, "", hq, 1);
        input.MinPrice = 1;
        var result = PricingEngine.Calculate(input, new SellingSettings { DontUndercutOwnListings = false }, hq,
            market with { Data = market.Data with { RecentHistory = recent } });
        if (result.Median is not { } median || result.BandLow is not { } low) return new(null, result.Reason);
        var floor = (uint)decimal.Ceiling(Math.Max(low, median * 0.8m));
        return new(floor, $"{sample}. Using latest {Math.Min(recent.Length, 20)} within {days} days: median {median:0.##}; floor = max(history-band lower bound, 80% of median), rounded up. Review before selling.");
    }
}
