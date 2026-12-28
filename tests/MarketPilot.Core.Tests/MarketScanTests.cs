using MarketPilot.Core.Config;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;
using Xunit;

namespace MarketPilot.Core.Tests;

public class MarketScanTests
{
    [Fact]
    public void ScanFiltersQualityAndInvalidRows_AndUsesNewestSale()
    {
        var data = new MarketData
        {
            ItemID = 42,
            Listings = [new(100, 1, false), new(80, 2, false), new(50, 1, true), new(0, 1, false), new(1, 0, false)],
            RecentHistory = [new(90, 1, false, 20), new(70, 1, false, 10), new(40, 1, true, 30),
                new(1, 0, false, 40), new(0, 1, false, 50), new(999, 1, false, 0)],
        };
        Assert.Equal(new MarketScan(80, 90, 2, 2), MarketScan.From(data, false));
        Assert.Equal(new MarketScan(50, 40, 1, 1), MarketScan.From(data, true));
    }

    [Fact]
    public void EmptyScanReportsNoPrices()
    {
        var scan = MarketScan.From(new MarketData { ItemID = 42 }, false);
        Assert.Equal(new MarketScan(null, null, 0, 0), scan);
        Assert.Contains("lowest listing none", scan.ToString());
        Assert.Contains("latest sale none", scan.ToString());
    }

    [Fact]
    public void ScanWithoutFloor_ObservesMarketButCannotRecommendSellingPrice()
    {
        var item = SellItem.CreateDefault(42, "Example", false, 99);
        var data = new MarketData
        {
            ItemID = 42, Listings = [new(100, 1, false)],
            RecentHistory = [new(100, 1, false, 1), new(100, 1, false, 2), new(100, 1, false, 3)],
        };
        Assert.Equal(100, MarketScan.From(data, false).LowestListing);
        // With the automatic minimum off, an entry with no floor gets no suggestion, as before D-122.
        var suggestion = PricingEngine.Calculate(item, new() { AutomaticMinPrice = false }, false,
            new("Gilgamesh", DateTimeOffset.UnixEpoch, data));
        Assert.Null(suggestion.Price);
        Assert.Contains("No min price", suggestion.Reason);
        Assert.Null(item.MinPrice);
    }

    [Fact]
    public void ScanWithoutFloor_SuggestsFromTheBandWhenTheAutomaticMinimumIsOn()
    {
        // D-122: the suggestion's floor is the band's lower bound, and nothing is written to the entry.
        var item = SellItem.CreateDefault(42, "Example", false, 99);
        var data = new MarketData
        {
            ItemID = 42, Listings = [new(50, 1, false)],
            RecentHistory = [new(100, 1, false, 1), new(100, 1, false, 2), new(100, 1, false, 3)],
        };
        var suggestion = PricingEngine.Calculate(item, new(), false, new("Gilgamesh", DateTimeOffset.UnixEpoch, data));
        Assert.Equal(100u, suggestion.Price); // the 50 ask is outside the band; the band's lower bound holds
        Assert.Contains("floor 100 (automatic)", suggestion.Reason);
        Assert.Null(item.MinPrice);

        item.MaxPrice = 90;
        Assert.Null(PricingEngine.Calculate(item, new(), false, new("Gilgamesh", DateTimeOffset.UnixEpoch, data)).Price);
    }
}
