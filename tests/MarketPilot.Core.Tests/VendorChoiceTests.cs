using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;
using MarketPilot.Core.Vendors;
using Xunit;

namespace MarketPilot.Core.Tests;

public class VendorChoiceTests
{
    private static VendorOffer Offer(uint territory, string npc = "Vral", uint price = 617) =>
        new(12888, 262987, 1, npc, new VendorPlace(territory, $"Zone {territory}", 0, 0, 0, true), price);

    private static BuyItem Milk(uint ceiling = 0, uint budget = 0) =>
        new() { ItemId = 12888, Name = "Yak Milk", Quantity = 555, MaxUnitPrice = ceiling, MaxSpend = budget };

    private static ItemScan Scan(BuyItem item, decimal? unitCost) => new(item, 555,
        unitCost is { } u ? [new WorldOffer(73, 99, (ulong)(u * 99), (int)u)] : [], null, null);

    [Fact] public void Choose_CurrentZoneThenPreferredThenCheapestTeleport_NeverUnreachable()
    {
        long? Rank(uint t) => t switch { 819 => 500, 129 => 900, 132 => -2, _ => null };
        IReadOnlyList<VendorOffer> offers = [Offer(819), Offer(129, "Limsa vendor"), Offer(132, "Free one"), Offer(400, "Far away")];
        Assert.Equal(400u, VendorChoice.Choose(offers, 400, 129, Rank)!.Place.TerritoryId); // standing there already
        Assert.Equal(129u, VendorChoice.Choose(offers, 1, 129, Rank)!.Place.TerritoryId);   // preferred city beats a free one
        Assert.Equal(132u, VendorChoice.Choose(offers, 1, 999, Rank)!.Place.TerritoryId);   // then free, then by fee
        Assert.Null(VendorChoice.Choose([Offer(400)], 1, 129, Rank));                        // cannot teleport there
    }

    [Fact] public void Decide_OnlyWhenStrictlyCheaperThanTheMarket()
    {
        var item = Milk();
        var pick = VendorChoice.Decide(item, 555, Scan(item, 700m), Offer(819));
        Assert.NotNull(pick);
        Assert.Equal((555, 342_435ul, 46_065L), (pick.Units, pick.Total, pick.Saving!.Value));
        Assert.Null(VendorChoice.Decide(item, 555, Scan(item, 617m), Offer(819)));   // a tie keeps the market
        Assert.Null(VendorChoice.Decide(item, 555, Scan(item, 616.6m), Offer(819))); // rounds to 617: not cheaper
    }

    [Fact] public void Decide_UsesTheVendorWhenTheMarketHasNothingWithinLimits()
    {
        var item = Milk();
        var pick = VendorChoice.Decide(item, 10, Scan(item, null), Offer(819));
        Assert.NotNull(pick);
        Assert.Null(pick.Saving);
    }

    [Fact] public void Decide_RespectsCeilingBudgetQualityAndNeed()
    {
        Assert.Null(VendorChoice.Decide(Milk(ceiling: 600), 10, Scan(Milk(), 700m), Offer(819)));
        var capped = VendorChoice.Decide(Milk(budget: 6_170), 555, Scan(Milk(), 700m), Offer(819));
        Assert.Equal(10, capped!.Units);
        var hq = Milk(); hq.Hq = true;
        Assert.Null(VendorChoice.Decide(hq, 10, Scan(hq, 700m), Offer(819)));
        Assert.Null(VendorChoice.Decide(Milk(), 0, Scan(Milk(), 700m), Offer(819)));
        Assert.Null(VendorChoice.Decide(Milk(), 10, Scan(Milk(), 700m), null));
    }
}
