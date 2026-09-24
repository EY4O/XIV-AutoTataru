using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class ShoppingTallyTests
{
    private const int Home = 73, Cheap = 40;
    private static readonly DateTimeOffset Now = new(2026, 9, 24, 8, 0, 0, TimeSpan.Zero);

    /// <summary>Three stacks of 10 at 100 gil on the cheap world: 1,050 each with the estimated 5% tax.</summary>
    private static MarketSnapshot Market() => new("Aether", Now, new()
    {
        ItemID = 42, LastUploadTime = Now.ToUnixTimeMilliseconds(),
        Listings = [new(100, 10, false, WorldID: Cheap), new(100, 10, false, WorldID: Cheap), new(100, 10, false, WorldID: Cheap)],
    });

    private static BuyItem Item(string name, int quantity) =>
        new() { ItemId = 42, Name = name, Quantity = quantity, MaxUnitPrice = 300 };

    [Fact]
    public void TallyIsWhatFinishingTheRouteCostsWithoutTheRunBudget()
    {
        // 03:30 live: a 100,000 run budget capped every entry's fill, so the route's 460,040 was not the list's cost.
        var item = Item("Prism", 30);
        var capped = ShoppingScan.Scan(item, 30, Market(), 2_000, Home);
        var full = ShoppingScan.Scan(item, 30, Market(), uint.MaxValue, Home);
        var route = ShoppingRoutePlanner.Build([capped], Home, 0, []);

        Assert.Equal(1_050ul, route.EstimatedSpend);          // one stack fits the 2,000 run budget
        var tally = ShoppingTally.Build(route, [full]);
        Assert.Equal(3_150ul, tally.Needed);                  // all three stacks
        Assert.Empty(tally.Short);
        Assert.Equal(4_000u, tally.SuggestedBudget);
    }

    [Fact]
    public void AnEntryItsWorldCannotFillIsNamedAsShort()
    {
        var plenty = Item("Prism", 20);
        var tooMany = Item("Cluster", 50);                    // only 30 are listed
        var route = ShoppingRoutePlanner.Build(
            [ShoppingScan.Scan(plenty, 20, Market(), 2_000, Home), ShoppingScan.Scan(tooMany, 50, Market(), 2_000, Home)],
            Home, 0, []);
        var tally = ShoppingTally.Build(route,
            [ShoppingScan.Scan(plenty, 20, Market(), uint.MaxValue, Home), ShoppingScan.Scan(tooMany, 50, Market(), uint.MaxValue, Home)]);

        Assert.Equal(2_100ul + 3_150ul, tally.Needed);
        Assert.Equal(["Cluster"], tally.Short);
    }

    [Fact]
    public void ItemBudgetStillLimitsTheTally()
    {
        var item = Item("Prism", 30);
        item.MaxSpend = 2_200;                                 // its own budget: two stacks
        var route = ShoppingRoutePlanner.Build([ShoppingScan.Scan(item, 30, Market(), 1_500, Home)], Home, 0, []);
        var tally = ShoppingTally.Build(route, [ShoppingScan.Scan(item, 30, Market(), uint.MaxValue, Home)]);

        Assert.Equal(2_100ul, tally.Needed);
        Assert.Equal(["Prism"], tally.Short);
    }

    [Theory]
    [InlineData(0ul, 0u)]
    [InlineData(1_000ul, 1_000u)]
    [InlineData(460_040ul, 461_000u)]
    [InlineData(ulong.MaxValue / 2, uint.MaxValue)]
    public void SuggestedBudgetRoundsUpToTheNextThousand(ulong needed, uint suggested) =>
        Assert.Equal(suggested, new ShoppingTally(needed, []).SuggestedBudget);
}
