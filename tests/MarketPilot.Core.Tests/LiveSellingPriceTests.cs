using MarketPilot.Core.Config;
using MarketPilot.Core.Game;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class LiveSellingPriceTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-21T19:00:00Z");
    private static SellItem Item() => new() { ItemId = 42, MinPrice = 1, StackSize = 1 };
    private static MarketSale Sale(int price, bool hq = false) => new(price, 1, hq, Now.AddDays(-1).ToUnixTimeSeconds());
    private static LiveMarketQuote Quote(int[] asks, params int[] sales) => new(42, false, "Gilgamesh", Now,
        asks.Select(p => new MarketListing(p, 1, false, "other")).ToArray(), sales.Select(p => Sale(p)).ToArray(), ["mine"]);
    private static MarketSnapshot Remote(params int[] sales) => new("Gilgamesh", Now, new()
    {
        ItemID = 42, LastUploadTime = Now.AddDays(-2).ToUnixTimeMilliseconds(),
        RecentHistory = sales.Select(p => Sale(p)).ToArray(), Listings = [new(999999999, 1, false)],
    });
    private static LivePriceResult Price(LiveMarketQuote quote, MarketSnapshot? remote = null, SellItem? item = null,
        SellingSettings? settings = null) => LiveSellingPrice.Calculate(item ?? Item(), settings ?? new(), false, quote, remote, "Gilgamesh", Now);

    [Fact] public void AnyHomeWorldWorks_ButQuotesAndFallbacksMustBeFromIt()
    {
        // M15: the live quote decides only on the home world it was captured on, and a Universalis fallback from any
        // other scope is ignored rather than mixed in.
        var quote = Quote([105], 100) with { World = "Homeworld" };
        LivePriceResult On(string home, MarketSnapshot? remote = null) =>
            LiveSellingPrice.Calculate(Item(), new(), false, quote, remote, home, Now);
        Assert.Equal(104u, On("Homeworld").Price);
        Assert.Null(On("Otherworld").Price);
        Assert.Null(On("").Price);
        // Three corroborating remote sales at 200 overrule one native sale only when they are from the same world.
        Assert.Contains("Universalis history", On("Homeworld", Remote(200, 200, 200) with { World = "Homeworld" }).Reason);
        Assert.Contains("in-game history", On("Homeworld", Remote(200, 200, 200) with { World = "North-Centre" }).Reason);
    }

    [Fact] public void OneNativeSaleAllowsUndercuttingWithinTwentyPercent()
    {
        var result = Price(Quote([105], 100));
        Assert.Equal(104u, result.Price); Assert.Equal(80, result.Low); Assert.Equal(120, result.High);
    }
    [Fact] public void ExtremeSalesAndBelowRangeDumpsDoNotSetThePrice()
    {
        var result = Price(Quote([50, 110, 999999999], 100, 100, 100, 999999999));
        Assert.Equal(109u, result.Price); Assert.Equal(120, result.High);
        Assert.Contains("1 below-range ignored", result.Reason);
    }
    [Fact] public void AsksAboveRangeAreUndercutWithinReferenceMarginAndMaxPrice()
    {
        Assert.Equal(179u, Price(Quote([180], 100, 100, 100)).Price);
        Assert.Equal(200u, Price(Quote([999999999], 100, 100, 100)).Price);
        var item = Item(); item.MaxPrice = 150;
        var capped = Price(Quote([999999999], 100, 100, 100), item: item);
        Assert.Equal(150u, capped.Price); Assert.Contains("capped at 150 (max price)", capped.Reason);
    }
    [Fact] public void LoneTrollAskIsCappedAtReferenceMargin()
    {
        // 19:23 live log: reference 98,687, only competitor 499,999 → listed 499,998. Default cap is 2× reference.
        var item = Item(); item.MinPrice = 89507;
        var result = Price(Quote([499999], 98687, 98687, 98687), item: item);
        Assert.Equal(197374u, result.Price); Assert.Contains("reference +100%", result.Reason);
        Assert.Equal(118424u, Price(Quote([499999], 98687, 98687, 98687), item: item,
            settings: new() { MaxAboveReferencePercent = 20 }).Price);
    }
    [Fact] public void ReasonCountsEachAskFilter()
    {
        var quote = Quote([110], 100) with { Listings = [new(90, 1, false, "mine"), new(85, 1, true, "other"), new(110, 1, false, "other")] };
        Assert.Contains("asks: 3 captured (1 HQ, competing), 0 other quality excluded, 1 own, 0 bulk, 0 below-range ignored", Price(quote).Reason);
        var hqItem = Item(); hqItem.Quality = ItemQuality.HqOnly;
        var hqQuote = quote with { Hq = true, History = [Sale(100, true)], Listings = [new(90, 1, false, "other"), new(110, 1, true, "other")] };
        var hqResult = LiveSellingPrice.Calculate(hqItem, new(), true, hqQuote, null, "Gilgamesh", Now);
        Assert.Equal(109u, hqResult.Price); Assert.Contains("1 other quality excluded", hqResult.Reason);
    }
    [Fact] public void GolbezRegression_UndercutsLowestAskAboveHistoryRange()
    {
        // 19:16 live log: reference 98,687, all asks above +20%; user expects 189,971, not the history price.
        var item = Item(); item.MinPrice = 89507;
        var result = Price(Quote([189972, 190000, 499998], 98687, 98687, 98687), item: item);
        Assert.Equal(189971u, result.Price); Assert.Contains("above +20%, still undercut", result.Reason);
    }
    [Fact] public void NqWithoutNqSalesUsesHqHistoryAndStillUndercutsNqAsks()
    {
        var quote = Quote([3300, 3900]) with { History = [Sale(3400, true), Sale(3500, true), Sale(3600, true)] };
        var result = Price(quote);
        Assert.Equal(3299u, result.Price); Assert.Contains("HQ in-game history (no NQ sales)", result.Reason);
        var item = Item(); item.MinPrice = 3000; item.MaxPrice = 3255;
        Assert.Equal(3255u, Price(quote, item: item).Price);
    }
    [Fact] public void PopcornRegression_NqUndercutsCheaperHqAsk()
    {
        // 19:35 live log: HQ reference 3,195; lowest NQ ask 3,194 but HQ asks at 3,189. User expects 3,188.
        var hqAsks = Enumerable.Repeat(new MarketListing(3189, 33, true, "other"), 4).Concat([new MarketListing(3194, 33, false, "other")]);
        var quote = Quote([]) with { Listings = hqAsks.ToArray(), History = [Sale(3195, true), Sale(3195, true), Sale(3195, true)] };
        var item = Item(); item.MinPrice = 3000; item.StackSize = 33;
        var result = Price(quote, item: item);
        Assert.Equal(3188u, result.Price); Assert.Contains("lowest credible ask 3,189 HQ", result.Reason);
    }
    [Fact] public void HqNeverFallsBackToNqHistory()
    {
        var item = Item(); item.Quality = ItemQuality.HqOnly;
        var quote = new LiveMarketQuote(42, true, "Gilgamesh", Now, [new(120, 1, true, "other")], [Sale(100), Sale(100), Sale(100)], ["mine"]);
        Assert.Null(LiveSellingPrice.Calculate(item, new(), true, quote, null, "Gilgamesh", Now).Price);
    }
    [Fact] public void NoHistoryCannotBeReplacedByAskingPrices()
    { Assert.Null(Price(Quote([100, 100, 100]), Remote()).Price); }
    [Fact] public void MissingNativeHistoryUsesRemoteSalesDespiteOldListingUpload()
    {
        var result = Price(Quote([105]), Remote(100));
        Assert.Equal(104u, result.Price); Assert.Contains("Universalis history", result.Reason);
    }
    [Fact] public void SparseInflatedSaleCannotOverruleCorroboratedRemoteHistory()
    { Assert.Equal(104u, Price(Quote([105], 999999999), Remote(100, 100, 100)).Price); }
    [Fact] public void ConflictingTwoSaleSampleNeedsFallback()
    {
        Assert.Null(Price(Quote([105], 100, 999999999)).Price);
        Assert.Equal(104u, Price(Quote([105], 100, 999999999), Remote(100, 100, 100)).Price);
    }
    [Fact] public void NativeClusterTakesPrecedenceOverRemoteHistory()
    { Assert.Equal(109u, Price(Quote([110], 100, 100, 100), Remote(500, 500, 500)).Price); }
    [Fact] public void OwnAsksAreExcludedByVerifiedRetainerIdentity()
    {
        var quote = Quote([110], 100) with { Listings = [new(90, 1, false, "mine"), new(110, 1, false, "other")] };
        Assert.Equal(109u, Price(quote).Price);
    }
    [Fact] public void MissingOwnershipPreventsPricingWhenProtectionEnabled()
    { Assert.Null(Price(Quote([100], 100) with { Listings = [new(100, 1, false)] }).Price); }
    [Fact] public void OldFutureAndZeroSalesCannotEstablishReference()
    {
        // HQ sales are an intended NQ fallback since D-037; see NqWithoutNqSalesUsesHqHistory…
        var quote = Quote([100]) with { History = [Sale(100) with { Timestamp = Now.AddDays(-31).ToUnixTimeSeconds() },
            Sale(100) with { Timestamp = Now.AddDays(1).ToUnixTimeSeconds() }, Sale(0)] };
        Assert.Null(Price(quote).Price);
    }
    [Fact] public void ExpiredOrMismatchedLiveQuotesCannotUseRemoteAsSubstitute()
    {
        var quote = Quote([100], 100);
        Assert.Null(Price(quote with { ItemId = 43 }, Remote(100)).Price);
        Assert.Null(Price(quote with { Hq = true }, Remote(100)).Price);
        Assert.Null(Price(quote with { World = "Other" }, Remote(100)).Price);
        Assert.Null(Price(quote with { CapturedAt = Now.AddMinutes(-6) }, Remote(100)).Price);
    }
    [Fact] public void StaleFetchWrongWorldOrItemRemoteHistoryIsRejected()
    {
        Assert.Null(Price(Quote([100]), Remote(100) with { FetchedAt = Now.AddMinutes(-6) }).Price);
        Assert.Null(Price(Quote([100]), Remote(100) with { World = "Other" }).Price);
        Assert.Null(Price(Quote([100]), Remote(100) with { Data = Remote(100).Data with { ItemID = 43 } }).Price);
    }
    [Fact] public void LimitsIntersectRangeInsteadOfAuthorizingAbsurdPrices()
    {
        var item = Item(); item.MinPrice = 105;
        Assert.Equal(105u, Price(Quote([100], 100), item: item).Price);
        Assert.Contains("raised to 105 (min price)", Price(Quote([100], 100), item: item).Reason);
        item.MinPrice = 121; Assert.Equal(121u, Price(Quote([100], 100), item: item).Price); // floor above +20% still lists
        item.MinPrice = 1; item.MaxPrice = 79; Assert.Null(Price(Quote([100], 100), item: item).Price);
        item.MinPrice = null; Assert.Null(Price(Quote([100], 100), item: item).Price);
    }
    [Fact] public void PercentUndercutCannotEscapeTheRange()
    {
        var item = Item(); item.UndercutOverride = new() { Mode = UndercutMode.Percent, Amount = 50 };
        Assert.Equal(80u, Price(Quote([100], 100), item: item).Price);
    }
    [Fact] public void BulkFilterAppliesAndCheaperHqCompetesWithNq()
    {
        var quote = Quote([110], 100) with { Listings = [new(90, 6, false, "other"), new(85, 1, true, "other"), new(110, 1, false, "other")] };
        var item = Item(); item.Strategy = PricingStrategy.IgnoreBulk;
        Assert.Equal(84u, Price(quote, item: item).Price); // bulk 90×6 excluded; HQ 85 competes (D-038)
        Assert.Equal(109u, Price(quote with { Listings = [new(90, 6, false, "other"), new(110, 1, false, "other")] }, item: item).Price);
    }
    [Fact] public void LivePlannerCannotFallBackToRemoteListingsOrExceedRangeForOwnListing()
    {
        var item = Item(); item.MaxListings = 2;
        var quotes = new Dictionary<(uint, bool), LiveMarketQuote>();
        SellAction? Next(RetainerListing[] all) => SellingPlan.Next([item], new(), [new(0, 0, 42, false, 1)], [], all,
            new Dictionary<(uint, bool), MarketSnapshot> { [(42, false)] = Remote(100) }, "Gilgamesh", new HashSet<string>(), Now,
            new HashSet<(uint, bool)>(), (_, _) => { }, quotes);
        Assert.Null(Next([]));
        quotes[(42, false)] = Quote([105], 100);
        Assert.Equal(104u, Next([])!.Price);
        // D-039: an own listing above the competitor (10,000 vs 105) no longer pins the new stack; follow the competitor.
        Assert.Equal(104u, Next([new(42, "Example", false, 1, 10000, 2, "Mine", 0, Now, Now)])!.Price);
    }

    private static SellAction? LiveNext(SellItem item, RetainerListing[] current, RetainerListing[] all, LiveMarketQuote quote,
        StockSlot[]? stock = null) => SellingPlan.Next([item], new() { RepriceThresholdPercent = 0, MinMinutesBetweenReprices = 0 },
        stock ?? [], current, all, new Dictionary<(uint, bool), MarketSnapshot>(), "Gilgamesh", new HashSet<string>(), Now,
        new HashSet<(uint, bool)>(), (_, _) => { }, new Dictionary<(uint, bool), LiveMarketQuote> { [(42, false)] = quote });
    private static RetainerListing Own(int price, uint slot, ulong retainer = 1) =>
        new(42, "Example", false, 33, (ulong)price, retainer, "Mine", slot, Now.AddHours(-1), Now);

    [Fact] public void RepriceFollowsCompetitorBelowSiblingOwnListings()
    {
        // D-039: ten own listings at 3,188; a competitor drops to 3,187. Siblings must not pin the price at 3,188.
        var item = Item(); item.MinPrice = 3000; item.MaxListings = 10;
        var own = Enumerable.Range(0, 10).Select(n => Own(3188, (uint)n)).ToArray();
        var quote = Quote([3187], 3195, 3195, 3195);
        var action = Assert.IsType<SellAction>(LiveNext(item, own, own, quote));
        Assert.True(action.Reprice); Assert.Equal(3186u, action.Price); Assert.Equal(3188u, action.PreviousPrice);
        Assert.Equal(33, action.Quantity);
    }
    [Fact] public void NoRepriceWhileOwnListingsAreStillCheapest()
    {
        // Competitor at 3,189 is above our 3,188: stay put, never undercut ourselves.
        var item = Item(); item.MinPrice = 3000; item.MaxListings = 10;
        var own = Enumerable.Range(0, 10).Select(n => Own(3188, (uint)n)).ToArray();
        Assert.Null(LiveNext(item, own, own, Quote([3189], 3195, 3195, 3195)));
    }
    [Fact] public void NewStackMatchesCheapestOwnListingInsteadOfUndercuttingIt()
    {
        var item = Item(); item.MinPrice = 3000; item.MaxListings = 10; item.StackSize = 33;
        var own = new[] { Own(3188, 0) };
        var action = Assert.IsType<SellAction>(LiveNext(item, own, own, Quote([3189], 3195, 3195, 3195),
            [new StockSlot(0, 2, 42, false, 33)]));
        Assert.False(action.Reprice); Assert.Equal(3188u, action.Price);
    }

    [Fact]
    public void LowestCompetingAskExcludesOwnAndCountsHqForNq()
    {
        var quote = Quote([]) with { Listings = [new(2990, 1, false, "mine"), new(3100, 1, false, "other"), new(3050, 1, true, "other")] };
        Assert.Equal(3050, LiveSellingPrice.LowestCompetingAsk(quote, false));
        Assert.Equal(3050, LiveSellingPrice.LowestCompetingAsk(quote, true));
        Assert.Null(LiveSellingPrice.LowestCompetingAsk(quote with { Listings = [new(2990, 1, false, "mine")] }, false));
    }

    [Fact]
    public void KeptListingExplainsThresholdAndIntervalOnce()
    {
        // The 13:46 live case: nine own stacks at 2,998, cheapest competitor 2,977, so 2,976 is only 0.73% away.
        var item = Item(); item.MinPrice = 2800; item.MaxListings = 10;
        var own = Enumerable.Range(0, 9).Select(n => Own(2998, (uint)n)).ToArray();
        var quote = Quote([2977], 3000, 3000, 3000);
        var notes = new List<string>();
        SellAction? Next(SellingSettings settings, RetainerListing[] listings) => SellingPlan.Next([item], settings, [], listings,
            listings, new Dictionary<(uint, bool), MarketSnapshot>(), "Gilgamesh", new HashSet<string>(), Now,
            new HashSet<(uint, bool)>(), (_, reason) => notes.Add(reason),
            new Dictionary<(uint, bool), LiveMarketQuote> { [(42, false)] = quote }, repriceNotes: new HashSet<(uint, bool)>());

        Assert.Null(Next(new() { RepriceThresholdPercent = 1, MinMinutesBetweenReprices = 30 }, own));
        // Once per item/quality, not once per listing.
        Assert.Contains("Kept 2,998", Assert.Single(notes));
        Assert.Contains("0.73% away", notes[0]);

        notes.Clear();
        var fresh = Enumerable.Range(0, 9).Select(n => Own(2998, (uint)n) with { FirstSeen = Now.AddMinutes(-5) }).ToArray();
        Assert.Null(Next(new() { RepriceThresholdPercent = 0, MinMinutesBetweenReprices = 30 }, fresh));
        Assert.Contains("reprice interval is 30 minutes", Assert.Single(notes));

        notes.Clear();
        var action = Assert.IsType<SellAction>(Next(new() { RepriceThresholdPercent = 0, MinMinutesBetweenReprices = 30 }, own));
        Assert.Equal(2976u, action.Price);
        Assert.Empty(notes);
    }

    [Fact]
    public void ListingsAtTheFloorAndNothingToListExplainThemselves()
    {
        // The 2026-09-23 13:53 live case: seven own stacks at the 2,800 minimum, cheapest competitor 2,758 HQ, and none
        // left in the retainer's bags. Nothing to do, which used to be logged as nothing at all.
        var item = Item(); item.MinPrice = 2800; item.MaxListings = 10;
        var own = Enumerable.Range(0, 7).Select(n => Own(2800, (uint)n)).ToArray();
        var quote = Quote([], 3000, 3000, 3000) with { Listings = [new(2758, 96, true, "other")] };
        var notes = new List<string>();
        SellAction? Next(StockSlot[] stock, RetainerListing[] listings, SellItem entry) => SellingPlan.Next([entry],
            new() { RepriceThresholdPercent = 0, MinMinutesBetweenReprices = 0 }, stock, listings, listings,
            new Dictionary<(uint, bool), MarketSnapshot>(), "Gilgamesh", new HashSet<string>(), Now, new HashSet<(uint, bool)>(),
            (_, reason) => notes.Add(reason), new Dictionary<(uint, bool), LiveMarketQuote> { [(42, false)] = quote },
            repriceNotes: new HashSet<(uint, bool)>(), listingNotes: new HashSet<(uint, bool)>());

        Assert.Null(Next([], own, item));
        Assert.Equal(2, notes.Count);
        Assert.Contains("Kept 2,800 (7 listings): already at the target price.", notes[0]);
        Assert.Contains("min price", notes[0]); // the pricing reason says the floor set the target
        Assert.Contains("none in this retainer's bags", notes[1]);

        notes.Clear();
        item.MaxListings = 7;
        Assert.Null(Next([new StockSlot(0, 2, 42, false, 33)], own, item));
        Assert.Contains("7 of the 7 allowed listings", notes[1]);

        notes.Clear();
        item.MaxListings = 10; item.Reserve = 50;
        Assert.Null(Next([new StockSlot(0, 2, 42, false, 33)], own, item));
        Assert.Contains("kept back by the reserve of 50", notes[1]);
    }
}
