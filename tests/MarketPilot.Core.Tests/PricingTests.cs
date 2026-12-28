using MarketPilot.Core.Config;
using MarketPilot.Core.Logging;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;
using Xunit;

namespace MarketPilot.Core.Tests;

public class PricingTests
{
    private static SellItem Item() => new() { ItemId = 42, MinPrice = 1, StackSize = 2 };
    private static MarketSnapshot Market(int[]? prices = null, MarketListing[]? listings = null) =>
        new("Gilgamesh", DateTimeOffset.UnixEpoch, new MarketData
        {
            ItemID = 42, LastUploadTime = 1000,
            Listings = listings ?? [new(101, 1, false)],
            RecentHistory = (prices ?? [80, 100, 120]).Select((p, i) => new MarketSale(p, 1, false, i + 1)).ToArray(),
        });

    [Fact]
    public void Default_InheritsStrategyAndOneGilUndercut_WithAuditableInputs()
    {
        var result = PricingEngine.Calculate(Item(), new(), false, Market());
        Assert.Equal(100u, result.Price);
        Assert.Equal(100m, result.Median);
        Assert.Equal(20m, result.Mad);
        Assert.Equal(60m, result.BandLow);
        Assert.Equal(140m, result.BandHigh);
        Assert.Equal(PricingStrategy.HistoryBand, result.Inputs.Strategy);
        Assert.Equal(3, result.Inputs.Sales.Length);
        Assert.Contains("ownership filter not applied", result.Reason);
        var log = new DecisionLog();
        Assert.Same(result, log.Record("Price", "Suggested", result.Reason, pricing: result).Pricing);
    }

    [Theory]
    [InlineData(2, 60)]
    [InlineData(1000, 140)]
    public void OutlierListings_ClampToBand(int listing, uint expected)
    {
        var result = PricingEngine.Calculate(Item(), new(), false, Market(listings: [new(listing, 1, false)]));
        Assert.Equal(expected, result.Price);
    }

    [Theory]
    [InlineData(150u, null, 150u)]
    [InlineData(1u, 50u, 50u)]
    public void HardLimits_ApplyAfterBand(uint min, uint? max, uint expected)
    {
        var item = Item(); item.MinPrice = min; item.MaxPrice = max;
        Assert.Equal(expected, PricingEngine.Calculate(item, new(), false, Market()).Price);
    }

    [Fact]
    public void PercentOverride_FloorsFractionalGil()
    {
        var item = Item(); item.UndercutOverride = new() { Mode = UndercutMode.Percent, Amount = 2.5m };
        Assert.Equal(98u, PricingEngine.Calculate(item, new(), false, Market()).Price);
    }

    [Fact]
    public void FlatUndercutLargerThanPrice_DoesNotUnderflow()
    {
        var item = Item(); item.UndercutOverride = new() { Amount = decimal.MaxValue };
        Assert.Equal(60u, PricingEngine.Calculate(item, new(), false, Market()).Price);
    }

    [Fact]
    public void HistoryOutlier_AndZeroMad_UseMedian()
    {
        var result = PricingEngine.Calculate(Item(), new(), false, Market([100, 100, 100, 1000000]));
        Assert.Equal(100u, result.Price);
        Assert.Equal(0m, result.Mad);
    }

    [Fact]
    public void EvenHistory_UsesMiddlePairMean()
    {
        var result = PricingEngine.Calculate(Item(), new(), false, Market([80, 90, 110, 120], []));
        Assert.Equal(100m, result.Median);
        Assert.Equal(15m, result.Mad);
    }

    [Fact]
    public void History_IsSortedByTimestampThenLimited()
    {
        var market = Market([100000, 80, 100, 120]);
        market = market with { Data = market.Data with { RecentHistory = market.Data.RecentHistory!.Reverse().ToArray() } };
        var result = PricingEngine.Calculate(Item(), new() { HistorySampleSize = 3 }, false, market);
        Assert.Equal(100m, result.Median);
    }

    [Fact]
    public void IgnoreBulk_ExcludesOnlyStacksAboveFiveTimesOurs()
    {
        var item = Item(); item.Strategy = PricingStrategy.IgnoreBulk;
        var result = PricingEngine.Calculate(item, new(), false,
            Market(listings: [new(70, 11, false), new(110, 10, false)]));
        Assert.Equal(109u, result.Price);
        Assert.Equal(110, result.LowestListing);
        item.Strategy = PricingStrategy.HistoryBand;
        Assert.Equal(69u, PricingEngine.Calculate(item, new(), false,
            Market(listings: [new(70, 11, false), new(110, 10, false)])).Price);
    }

    [Fact]
    public void NoCompetingListings_UsesMedianWithoutUndercut()
    {
        var result = PricingEngine.Calculate(Item(), new(), false, Market(listings: []));
        Assert.Equal(100u, result.Price);
        Assert.Null(result.LowestListing);
    }

    [Fact]
    public void OwnRetainers_AreExcludedWhenKnownAndEnabled()
    {
        var market = Market(listings: [new(70, 1, false, "ours"), new(110, 1, false, "other")]);
        var own = new HashSet<string> { "ours" };
        var result = PricingEngine.Calculate(Item(), new(), false, market, own);
        Assert.Equal(109u, result.Price);
        Assert.DoesNotContain("unavailable", result.Reason);
        Assert.Equal(69u, PricingEngine.Calculate(Item(), new() { DontUndercutOwnListings = false }, false, market, own).Price);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnyEntry_PricesActualQualityWithoutMixing(bool hq)
    {
        var item = Item(); item.Quality = ItemQuality.Any;
        var market = Market() with { Data = new MarketData
        {
            ItemID = 42, Listings = [new(101, 1, false), new(1001, 1, true)],
            RecentHistory = [new(80, 1, false, 1), new(100, 1, false, 2), new(120, 1, false, 3),
                new(800, 1, true, 1), new(1000, 1, true, 2), new(1200, 1, true, 3)],
        }};
        Assert.Equal(hq ? 1000u : 100u, PricingEngine.Calculate(item, new(), hq, market).Price);
    }

    [Fact]
    public void InvalidMarketRows_DoNotAffectBandOrLowestListing()
    {
        var market = Market();
        market = market with { Data = market.Data with
        {
            Listings = [new(0, 1, false), new(1, 0, false), new(101, 1, false)],
            RecentHistory = [.. market.Data.RecentHistory!, new(0, 1, false, 10),
                new(10000, 0, false, 11), new(10000, 1, false, 0)],
        }};
        Assert.Equal(100u, PricingEngine.Calculate(Item(), new(), false, market).Price);
    }

    [Theory]
    [InlineData("floor")]
    [InlineData("disabled")]
    [InlineData("limits")]
    [InlineData("quality")]
    [InlineData("strategy")]
    [InlineData("undercut")]
    [InlineData("historySize")]
    [InlineData("itemId")]
    [InlineData("history")]
    public void UnsafeInputs_SkipWithReason(string failure)
    {
        var item = Item(); var settings = new SellingSettings(); var market = Market();
        switch (failure)
        {
            case "floor": item.MinPrice = null; settings.AutomaticMinPrice = false; break; // D-122: off keeps the old rule
            case "disabled": item.Enabled = false; break;
            case "limits": item.MaxPrice = 0; break;
            case "quality": item.Quality = ItemQuality.HqOnly; break;
            case "strategy": settings.DefaultStrategy = PricingStrategy.GlobalDefault; break;
            case "undercut": item.UndercutOverride = new() { Mode = (UndercutMode)99 }; break;
            case "historySize": settings.HistorySampleSize = 0; break;
            case "itemId": market = market with { Data = market.Data with { ItemID = 43 } }; break;
            case "history": market = Market([100, 100]); break;
        }
        var result = PricingEngine.Calculate(item, settings, false, market);
        Assert.Null(result.Price);
        Assert.NotEmpty(result.Reason);
    }
}
