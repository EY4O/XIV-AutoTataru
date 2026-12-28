using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

/// <summary>The run budget a Shop run proposes and accepts (M18e, D-123).</summary>
public class ShopApprovalTests
{
    private const int Home = 73, Cheap = 40;
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 8, 0, 0, TimeSpan.Zero);

    private static ShoppingTally Needs(ulong gil) => new(gil, []);

    [Theory]
    [InlineData(41_300ul, 20, 50_000u)]   // 49,560 rounds up
    [InlineData(41_300ul, 10, 46_000u)]   // 45,430 rounds up
    [InlineData(41_300ul, 0, 42_000u)]    // no headroom: the estimate alone, rounded up
    [InlineData(1_000ul, 0, 1_000u)]      // already a round figure
    [InlineData(1ul, 20, 1_000u)]
    public void ProposalIsTheEstimatePlusHeadroomRoundedUp(ulong needed, int headroom, uint proposed) =>
        Assert.Equal(proposed, ShopApproval.Propose(Needs(needed), 0, headroom));

    [Fact]
    public void ASavedCapHoldsTheProposalDown()
    {
        Assert.Equal(30_000u, ShopApproval.Propose(Needs(41_300), 30_000, 20));
        Assert.Equal(50_000u, ShopApproval.Propose(Needs(41_300), 80_000, 20));   // a cap above it changes nothing
    }

    [Fact]
    public void NothingToBuyGivesNoProposal()
    {
        Assert.Null(ShopApproval.Propose(Needs(0), 0, 20));
        Assert.Null(ShopApproval.Propose(null, 0, 20));
    }

    [Fact]
    public void HeadroomIsClampedAndAHugeEstimateDoesNotOverflow()
    {
        Assert.Equal(20_000u, ShopApproval.Propose(Needs(10_000), 0, 500));   // 500% is treated as 100%
        Assert.Equal(10_000u, ShopApproval.Propose(Needs(10_000), 0, -5));    // below 0 is treated as 0
        Assert.Equal(uint.MaxValue, ShopApproval.Propose(Needs(ulong.MaxValue / 2), 0, 100));
    }

    [Fact]
    public void AFigureOfZeroOrOverTheSavedCapIsRefused()
    {
        Assert.NotNull(ShopApproval.Check(0, 0));
        Assert.NotNull(ShopApproval.Check(0, 10_000));
        Assert.Contains("10,000", ShopApproval.Check(10_001, 10_000));
        Assert.Null(ShopApproval.Check(10_000, 10_000));
        Assert.Null(ShopApproval.Check(9_999, 10_000));
    }

    [Fact]
    public void WithNoSavedCapAnyFigureAboveZeroIsAccepted()
    {
        Assert.Null(ShopApproval.Check(1, 0));
        Assert.Null(ShopApproval.Check(uint.MaxValue, 0));
    }

    [Fact]
    public void PlanningBudgetIsTheSavedCapOrNoLimit()
    {
        Assert.Equal(uint.MaxValue, ShopApproval.PlanningBudget(0));
        Assert.Equal(5_000u, ShopApproval.PlanningBudget(5_000));
    }

    [Fact]
    public void WithNoSavedCapOneScanPlansTheWholeListAndTheRouteAgreesWithTheTally()
    {
        // Before M18e the scan planned with a saved budget, so a second scan was needed once the budget was raised.
        var market = new MarketSnapshot("Aether", Now, new()
        {
            ItemID = 42, LastUploadTime = Now.ToUnixTimeMilliseconds(),
            Listings = [new(100, 10, false, WorldID: Cheap), new(100, 10, false, WorldID: Cheap), new(100, 10, false, WorldID: Cheap)],
        });
        var item = new BuyItem { ItemId = 42, Name = "Prism", Quantity = 30, MaxUnitPrice = 300 };
        var planned = ShoppingScan.Scan(item, 30, market, ShopApproval.PlanningBudget(0), Home);
        var full = ShoppingScan.Scan(item, 30, market, uint.MaxValue, Home);
        var route = ShoppingRoutePlanner.Build([planned], Home, 0, []);
        var tally = ShoppingTally.Build(route, [full]);

        Assert.Equal(3_150ul, route.EstimatedSpend);          // three stacks at 1,050 with the estimated tax
        Assert.Equal(route.EstimatedSpend, tally.Needed);
        Assert.Equal(4_000u, ShopApproval.Propose(tally, 0, 20));   // 3,780 rounds up
    }
}
