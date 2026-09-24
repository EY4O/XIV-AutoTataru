using System.Globalization;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Pricing;

/// <summary>Observed prices only. A scan needs no sell-list entry and never supplies a selling floor.</summary>
public sealed record MarketScan(int? LowestListing, int? LatestSale, int ListingCount, int SaleCount)
{
    public static MarketScan From(MarketData data, bool hq)
    {
        var listings = (data.Listings ?? []).Where(l => l.Hq == hq && l.PricePerUnit > 0 && l.Quantity > 0).ToArray();
        var sales = (data.RecentHistory ?? []).Where(s => s.Hq == hq && s.PricePerUnit > 0 && s.Quantity > 0 && s.Timestamp > 0)
            .OrderByDescending(s => s.Timestamp).ToArray();
        return new(listings.Select(l => (int?)l.PricePerUnit).Min(), sales.FirstOrDefault()?.PricePerUnit,
            listings.Length, sales.Length);
    }

    public string ChatSummary(string world) => $" — {world}; " +
        $"Lowest listing {LowestListing?.ToString("N0", CultureInfo.InvariantCulture) ?? "none"} | " +
        $"Latest sale {LatestSale?.ToString("N0", CultureInfo.InvariantCulture) ?? "none"} gil/unit | " +
        $"Currently {ListingCount:N0} listings, {SaleCount:N0} returned sales (matching quality).";

    private string Summary =>
        $"lowest listing {LowestListing?.ToString() ?? "none"}, latest sale {LatestSale?.ToString() ?? "none"} gil/unit; " +
        $"{ListingCount} listings, {SaleCount} returned sales (matching quality).";

    public override string ToString() => "Market scan: " + Summary;
}
