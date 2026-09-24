using MarketPilot.Core.Config;
using MarketPilot.Core.Game;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class SellingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static SellItem Item() => new() { ItemId = 42, ItemName = "Example", MinPrice = 80, StackSize = 10, Reserve = 3 };
    private static MarketSnapshot Market() => new("Gilgamesh", Now, new()
    {
        ItemID = 42, LastUploadTime = Now.ToUnixTimeMilliseconds(),
        Listings = [new(95, 1, false, RetainerName: "Other"), new(85, 1, false, RetainerName: "Mine")],
        RecentHistory = [new(90, 1, false, Now.ToUnixTimeSeconds()), new(100, 1, false, Now.ToUnixTimeSeconds()), new(110, 1, false, Now.ToUnixTimeSeconds())],
    });
    private static SellAction? Plan(SellItem item, RetainerListing[]? current = null, RetainerListing[]? all = null,
        MarketSnapshot? market = null, SellingSettings? settings = null) => SellingPlan.Next([item], settings ?? new(),
        [new(0, 2, 42, false, 8)], current ?? [], all ?? current ?? [], new Dictionary<(uint, bool), MarketSnapshot> { [(42, false)] = market ?? Market() },
        "Gilgamesh", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Mine" }, Now, new HashSet<(uint, bool)>(), (_, _) => { });

    [Fact] public void ItemsTheRetainerDoesNotHoldAreSkippedQuietly()
    {
        var logged = new List<string>();
        var item = Item(); item.MinPrice = null; // would normally log a missing-floor skip
        Assert.Null(SellingPlan.Next([item], new(), [], [], [], new Dictionary<(uint, bool), MarketSnapshot>(),
            "Gilgamesh", new HashSet<string>(), Now, new HashSet<(uint, bool)>(), (_, reason) => logged.Add(reason)));
        Assert.Empty(logged);
        SellingPlan.Next([item], new(), [new(0, 2, 42, false, 8)], [], [], new Dictionary<(uint, bool), MarketSnapshot>(),
            "Gilgamesh", new HashSet<string>(), Now, new HashSet<(uint, bool)>(), (_, reason) => logged.Add(reason));
        Assert.Single(logged); // held stock still explains its skip
    }
    [Fact] public void Listing_NeverExceedsMarketBoardStackOf99()
    {
        var item = Item(); item.StackSize = 999; item.Reserve = 0;
        var action = SellingPlan.Next([item], new(), [new(0, 2, 42, false, 500)], [], [],
            new Dictionary<(uint, bool), MarketSnapshot> { [(42, false)] = Market() },
            "Gilgamesh", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Mine" }, Now, new HashSet<(uint, bool)>(), (_, _) => { });
        Assert.Equal(99, Assert.IsType<SellAction>(action).Quantity);
    }

    [Fact] public void EveryHomeWorldPricesItsOwnData_AndNoOtherScope()
    {
        // M15: any home world works, and data from any other scope (another world, a data-centre scan) never prices a
        // listing or suggests a floor.
        var home = Market() with { World = "Homeworld" };
        Assert.True(SellingPlan.Fresh(home, "Homeworld", Now));
        Assert.False(SellingPlan.Fresh(home, "Otherworld", Now));
        Assert.False(SellingPlan.Fresh(home with { World = "North-Centre" }, "Homeworld", Now));
        Assert.False(SellingPlan.Fresh(home, "", Now));
        Assert.Equal(80u, FloorSuggestion.Calculate(42, false, home, "Homeworld", Now).Price);
        Assert.Null(FloorSuggestion.Calculate(42, false, home, "Otherworld", Now).Price);

        var logged = new List<string>();
        SellAction? Next(string world) => SellingPlan.Next([Item()], new(), [new(0, 2, 42, false, 8)], [], [],
            new Dictionary<(uint, bool), MarketSnapshot> { [(42, false)] = home }, world,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Mine" }, Now, new HashSet<(uint, bool)>(),
            (_, reason) => logged.Add(reason));
        Assert.NotNull(Next("Homeworld"));
        Assert.Null(Next("Otherworld"));
        Assert.Contains("stale market data", Assert.Single(logged));
    }

    [Fact] public void Floor_UsesRecentQualityHistoryAndConservativeBand()
    {
        Assert.Equal(80u, FloorSuggestion.Calculate(42, false, Market(), "Gilgamesh", Now).Price);
        Assert.Null(FloorSuggestion.Calculate(42, true, Market(), "Gilgamesh", Now).Price);
        var stale = Market() with { Data = Market().Data with { LastUploadTime = Now.AddDays(-2).ToUnixTimeMilliseconds() } };
        Assert.Null(FloorSuggestion.Calculate(42, false, stale, "Gilgamesh", Now).Price);
        Assert.Null(FloorSuggestion.Calculate(43, false, Market(), "Gilgamesh", Now).Price);
    }
    [Fact] public void Floor_ExpandsHistoryForGolbezInsteadOfRejectingTwentyReturnedSales()
    {
        // Public Universalis response observed 2026-09-21: only one of 20 sales is within 7 days.
        var now = DateTimeOffset.Parse("2026-09-21T17:56:10Z");
        (int Price, string Date)[] observed = [
            (189967, "2026-09-20T17:44:56Z"), (125048, "2026-09-12T02:54:11Z"),
            (99767, "2026-09-07T06:02:45Z"), (98687, "2026-09-07T06:02:43Z"),
            (123999, "2026-09-06T09:18:13Z"), (499998, "2026-08-29T02:52:12Z"),
            (189999, "2026-08-25T06:21:21Z"), (95900, "2026-08-24T21:46:49Z"),
            (95991, "2026-08-24T00:32:51Z"), (78999, "2026-08-23T16:40:02Z"),
            (78999, "2026-08-22T15:06:38Z"), (75000, "2026-08-22T09:15:21Z"),
            (75000, "2026-08-22T02:53:49Z"), (75000, "2026-08-21T23:44:31Z"),
            (75000, "2026-08-21T11:20:11Z"), (78999, "2026-08-19T09:28:51Z"),
            (78999, "2026-08-19T01:03:19Z"), (78999, "2026-08-19T00:39:09Z"),
            (78999, "2026-08-19T00:39:07Z"), (78997, "2026-08-19T00:39:06Z"),
        ];
        var market = new MarketSnapshot("Gilgamesh", now, new() {
            ItemID = 41477, LastUploadTime = DateTimeOffset.Parse("2026-09-21T15:24:38Z").ToUnixTimeMilliseconds(),
            RecentHistory = observed.Select(s => new MarketSale(s.Price, 1, false,
                DateTimeOffset.Parse(s.Date).ToUnixTimeSeconds())).ToArray() });
        var suggestion = FloorSuggestion.Calculate(41477, false, market, "Gilgamesh", now);
        Assert.Equal(89507u, suggestion.Price);
        Assert.Contains("1 valid NQ sales within 7 days; 10 within 30 days", suggestion.Reason);
        Assert.Contains("expanded lookback", suggestion.Reason);
    }

    [Fact] public void Floor_PrefersSevenDayHistoryWhenSufficient()
    {
        var market = Market();
        var older = Enumerable.Repeat(new MarketSale(10000, 1, false, Now.AddDays(-10).ToUnixTimeSeconds()), 10);
        market = market with { Data = market.Data with { RecentHistory = market.Data.RecentHistory!.Concat(older).ToArray() } };
        var suggestion = FloorSuggestion.Calculate(42, false, market, "Gilgamesh", Now);
        Assert.Equal(80u, suggestion.Price);
        Assert.Contains("within 7 days", suggestion.Reason);
        Assert.DoesNotContain("expanded lookback", suggestion.Reason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Floor_StillRequiresThreeValidSameQualitySalesWithinThirtyDays(int count)
    {
        var sales = Enumerable.Repeat(new MarketSale(100, 1, false, Now.AddDays(-10).ToUnixTimeSeconds()), count)
            .Concat([
                new(100, 1, false, Now.AddDays(-31).ToUnixTimeSeconds()),
                new(100, 1, false, Now.AddDays(1).ToUnixTimeSeconds()),
                new(100, 1, true, Now.ToUnixTimeSeconds()),
                new(0, 1, false, Now.ToUnixTimeSeconds()),
                new(100, 0, false, Now.ToUnixTimeSeconds()),
            ]).ToArray();
        var market = Market() with { Data = Market().Data with { RecentHistory = sales } };
        var suggestion = FloorSuggestion.Calculate(42, false, market, "Gilgamesh", Now);
        Assert.Null(suggestion.Price);
        Assert.Contains($"{count} within 30 days", suggestion.Reason);
        Assert.Contains("Need at least 3", suggestion.Reason);
    }

    [Fact] public void ClearingFloorChangesRevision_EvenWhenAlreadyEmpty()
    {
        var item = new SellItem(); var revision = item.MinPriceRevision;
        item.MinPrice = null;
        Assert.True(item.MinPriceRevision > revision);
    }
    [Fact] public void Plan_PreservesReserveAndExcludesOwnMarketName()
    {
        var action = Assert.IsType<SellAction>(Plan(Item()));
        Assert.Equal(5, action.Quantity); Assert.Equal(94u, action.Price); Assert.False(action.Reprice);
        Assert.Equal(2, action.SourceSlot);
    }
    [Fact] public void Plan_RespectsAllRetainerListingLimit()
    {
        var other = new RetainerListing(42, "Example", false, 1, 100, 2, "Mine", 0, Now, Now);
        Assert.Null(Plan(Item(), all: [other]));
    }
    [Fact] public void Plan_RejectsUnknownOwnershipStaleDataAndMissingFloor()
    {
        Assert.Null(Plan(Item(), market: Market() with { Data = Market().Data with { Listings = [new(90, 1, false)] } }));
        Assert.Null(Plan(Item(), market: Market() with { FetchedAt = Now.AddMinutes(-6) }));
        var item = Item(); item.MinPrice = null; Assert.Null(Plan(item));
    }
    [Fact] public void Plan_RepricesCurrentListingButDoesNotUndercutAnotherOwnListing()
    {
        var current = new RetainerListing(42, "Example", false, 1, 150, 1, "Mine", 0, Now.AddHours(-1), Now);
        var other = current with { RetainerId = 2, UnitPrice = 105 };
        Assert.Equal(94u, Plan(Item(), [current])!.Price);
        Assert.Equal(105u, Plan(Item(), [current], [current, other])!.Price);
        Assert.Null(Plan(Item(), [current with { FirstSeen = Now }]));
    }
    [Fact] public void Plan_WithoutRepricing_ListsAnotherStackInsteadOfRepricing()
    {
        var item = Item(); item.MaxListings = 2;
        var current = new RetainerListing(42, "Example", false, 1, 150, 1, "Mine", 0, Now.AddHours(-1), Now);
        var action = SellingPlan.Next([item], new(), [new(0, 2, 42, false, 8)], [current], [current],
            new Dictionary<(uint, bool), MarketSnapshot> { [(42, false)] = Market() },
            "Gilgamesh", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Mine" }, Now, new HashSet<(uint, bool)>(), (_, _) => { },
            allowReprice: false);
        Assert.False(Assert.IsType<SellAction>(action).Reprice);
        Assert.Equal(1, action.MarketSlot);
    }
    [Fact] public void Plan_HardCeilingWinsOverOwnListingGuard()
    {
        var item = Item(); item.MaxPrice = 100; item.MaxListings = 2;
        var own = new RetainerListing(42, "Example", false, 1, 150, 2, "Mine", 0, Now, Now);
        Assert.Null(Plan(item, all: [own]));
    }
    [Fact] public void Match_ExactQualityOverridesAny()
    {
        var any = Item(); any.Quality = ItemQuality.Any;
        var exact = Item(); exact.Enabled = false;
        Assert.Same(exact, SellingPlan.Match([any, exact], 42, false));
        Assert.Same(any, SellingPlan.Match([any, exact], 42, true));
    }
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 20)]
    [InlineData(true, false, 20)]
    public void AnyReserveNeverBorrowsStockOwnedByAnExactOverride(bool exactHq, bool disabled, int exactPriority)
    {
        var any = Item(); any.Quality = ItemQuality.Any; any.Reserve = 10; any.MaxListings = 10;
        var exact = Item(); exact.Quality = exactHq ? ItemQuality.HqOnly : ItemQuality.NqOnly;
        exact.Reserve = 0; exact.Enabled = !disabled; exact.Priority = exactPriority; exact.MaxListings = 10;
        var market = Market();
        var hqMarket = market with { Data = market.Data with {
            Listings = market.Data.Listings!.Select(l => l with { Hq = true }).ToArray(),
            RecentHistory = market.Data.RecentHistory!.Select(s => s with { Hq = true }).ToArray() } };
        var stock = new List<StockSlot> { new(0, 0, 42, false, 10), new(0, 1, 42, true, 10) };
        var markets = new Dictionary<(uint, bool), MarketSnapshot> { [(42, false)] = market, [(42, true)] = hqMarket };
        var skipped = new HashSet<(uint, bool)>();
        SellAction? Next() => SellingPlan.Next([any, exact], new(), stock, [], [], markets,
            "Gilgamesh", new HashSet<string> { "Mine" }, Now, skipped, (_, _) => { });
        if (!disabled)
        {
            var action = Assert.IsType<SellAction>(Next());
            Assert.Same(exact, action.Item); Assert.Equal(exactHq, action.Hq); Assert.Equal(10, action.Quantity);
            stock.RemoveAll(s => s.Hq == exactHq);
        }
        Assert.Null(Next());
        Assert.Equal(10, stock.Where(s => s.Hq != exactHq).Sum(s => s.Quantity));
    }
    [Fact] public void Runner_HaltThenResumeNeverResumesOldRun()
    {
        var halt = new HaltSwitch(); var runner = new TaskRunner(halt); var calls = 0;
        runner.Start([new("act", () => { calls++; return StepResult.Done; }, TimeSpan.FromSeconds(1))]);
        halt.Halt("stop"); halt.Reset(); runner.Tick();
        Assert.Equal(0, calls); Assert.False(runner.Running);
    }
    [Fact] public void Runner_TimeoutNeverPollsOrRetriesMutation()
    {
        var time = Now; var halt = new HaltSwitch(); var runner = new TaskRunner(halt, () => time); var calls = 0;
        runner.Start([new("act", () => { calls++; return StepResult.Wait; }, TimeSpan.FromSeconds(1))]);
        runner.Tick(); time = time.AddSeconds(2); runner.Tick(); runner.Tick();
        Assert.Equal(1, calls); Assert.True(halt.IsHalted); Assert.False(runner.Running);
    }
    [Fact] public void Runner_ExplicitReadRetriesAreBoundedAndStepsAdvance()
    {
        var halt = new HaltSwitch(); var runner = new TaskRunner(halt); var calls = 0;
        runner.Start([new("read", () => ++calls == 1 ? StepResult.Retry : StepResult.Done, TimeSpan.FromSeconds(1), 1)]);
        runner.Tick(); runner.Tick(); runner.Tick();
        Assert.Equal("Complete", runner.Status); Assert.False(halt.IsHalted);
        runner.Start([new("read", () => StepResult.Retry, TimeSpan.FromSeconds(1))]);
        runner.Tick(); Assert.True(halt.IsHalted);
    }
    [Fact] public void Runner_SequenceWaitsForCompletion_AndFailureNeverAdvances()
    {
        var halt = new HaltSwitch(); var runner = new TaskRunner(halt); var ready = false; var next = 0;
        runner.Start([
            new("first retainer", () => ready ? StepResult.Done : StepResult.Wait, TimeSpan.FromMinutes(1)),
            new("next retainer", () => { next++; throw new InvalidOperationException("Changed character"); }, TimeSpan.FromMinutes(1)),
            new("must not run", () => { next++; return StepResult.Done; }, TimeSpan.FromMinutes(1)),
        ]);
        runner.Tick(); runner.Tick(); Assert.Equal(0, next);
        ready = true; runner.Tick(); runner.Tick(); runner.Tick();
        Assert.Equal(1, next); Assert.True(halt.IsHalted);
    }

    [Fact] public void StoppingAnIdleRunnerUpdatesStatusWithoutLogging()
    {
        var runner = new TaskRunner(new HaltSwitch()); var logged = new List<string>();
        runner.Changed += logged.Add;
        runner.Stop("Stopped; restart explicitly");
        Assert.Empty(logged);
        Assert.Equal("Stopped; restart explicitly", runner.Status);
        runner.Start([new("Wait", () => StepResult.Wait, TimeSpan.FromMinutes(1))]);
        runner.Stop("Stopped");
        Assert.Equal(["Starting", "Stopped"], logged);
    }
}
