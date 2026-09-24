using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class ShoppingRouteTests
{
    private const int Home = 63, Cheap = 21, Dearer = 30;

    private static BuyItem Item(string name) => new() { ItemId = 42, Name = name, Quantity = 40, MaxUnitPrice = 300 };

    /// <param name="unit">Gil per unit including tax, so the saving maths is easy to read.</param>
    private static WorldOffer Offer(int world, int units, int unit) => new(world, units, (ulong)(units * unit), unit);

    private static ItemScan Scan(BuyItem item, WorldOffer? home, params WorldOffer[] others)
    {
        var offers = (home == null ? others : others.Append(home)).OrderBy(o => o.UnitCost).ToList();
        return new(item, 40, offers, home, null);
    }

    [Fact]
    public void RouteSendsEachEntryToItsCheapestWorldAndCountsTheSaving()
    {
        var item = Item("Prism");
        var route = ShoppingRoutePlanner.Build(
            [Scan(item, Offer(Home, 40, 200), Offer(Cheap, 40, 150), Offer(Dearer, 40, 260))], Home, 1_000, []);

        var stop = Assert.Single(route.Stops);
        Assert.Equal(Cheap, stop.WorldId);
        Assert.Equal(6_000ul, route.EstimatedSpend);
        Assert.Equal(2_000, route.EstimatedSaving);   // 40 × 200 at home against 6,000
        Assert.True(route.Travels);
        Assert.Null(route.Note);
    }

    [Fact]
    public void SavingIsOnlyStatedWhereThereIsSomethingHereToCompare()
    {
        // D-099, 17:27 live: "saving around 0" for a route whose items were not available here at all.
        var milk = Item("Yak Milk"); var cookie = new BuyItem { ItemId = 43, Name = "Sideritis Cookie", Quantity = 1 };
        var neither = ShoppingRoutePlanner.Build([Scan(milk, null, Offer(Cheap, 40, 150)), Scan(cookie, null, Offer(Dearer, 1, 136))],
            Home, 1_000, []);
        Assert.Equal(["Yak Milk", "Sideritis Cookie"], neither.Uncompared);
        Assert.StartsWith("no saving figure: Yak Milk, Sideritis Cookie are not available here", neither.SavingSummary());

        var mixed = ShoppingRoutePlanner.Build([Scan(milk, Offer(Home, 40, 200), Offer(Cheap, 40, 150)),
            Scan(cookie, null, Offer(Dearer, 1, 136))], Home, 1_000, []);
        Assert.Equal("saving around 2,000 against buying here, not counting Sideritis Cookie, which is not available here " +
            "within limits", mixed.SavingSummary());

        var plain = ShoppingRoutePlanner.Build([Scan(milk, Offer(Home, 40, 200), Offer(Cheap, 40, 150))], Home, 1_000, []);
        Assert.Equal("saving around 2,000 against buying everything here", plain.SavingSummary());
    }

    [Fact]
    public void AWorldThatDoesNotEarnTheTripIsDroppedBackToHome()
    {
        var item = Item("Prism");
        var scans = new[] { Scan(item, Offer(Home, 40, 200), Offer(Cheap, 40, 190)) }; // saves only 400
        var route = ShoppingRoutePlanner.Build(scans, Home, 1_000, []);

        var stop = Assert.Single(route.Stops);
        Assert.Equal(Home, stop.WorldId);
        Assert.Equal(8_000ul, route.EstimatedSpend);
        Assert.Equal(0, route.EstimatedSaving);
        Assert.Equal((Cheap, 400L), Assert.Single(route.Skipped));
        Assert.False(route.Travels);
        Assert.Equal("Everything is cheapest here; no travel needed.", route.Note);
    }

    [Fact]
    public void StopsGroupByWorldAndOrderHomeFirstThenBiggestSaving()
    {
        var first = Item("Prism");
        var second = Item("Dye"); second.ItemId = 43;
        var third = Item("Ink"); third.ItemId = 44;
        var route = ShoppingRoutePlanner.Build(
        [
            Scan(first, Offer(Home, 40, 200), Offer(Cheap, 40, 100)),    // saves 4,000
            Scan(second, Offer(Home, 40, 200), Offer(Dearer, 40, 150)),  // saves 2,000
            Scan(third, Offer(Home, 40, 100)),                           // cheapest at home
        ], Home, 1_000, []);

        Assert.Equal([Home, Cheap, Dearer], route.Stops.Select(s => s.WorldId));
        Assert.Equal("Ink", Assert.Single(route.Stops[0].Items).Item.Name);
        Assert.Equal(6_000, route.EstimatedSaving);
        Assert.Equal(14_000ul, route.EstimatedSpend);
    }

    [Fact]
    public void AllowedWorldsRestrictTheRouteButNeverExcludeHome()
    {
        var item = Item("Prism");
        var scans = new[] { Scan(item, Offer(Home, 40, 200), Offer(Cheap, 40, 100), Offer(Dearer, 40, 150)) };

        Assert.Equal(Dearer, Assert.Single(ShoppingRoutePlanner.Build(scans, Home, 1_000, [Dearer]).Stops).WorldId);
        // With only an unlisted world allowed, the entry falls back to this world rather than being dropped.
        Assert.Equal(Home, Assert.Single(ShoppingRoutePlanner.Build(scans, Home, 1_000, [99]).Stops).WorldId);
    }

    [Fact]
    public void TheRouteSaysWhenTickedWorldsHideACheaperOne()
    {
        // D-104, 21:11 live: only Gilgamesh ticked, and the route said "Everything is cheapest here" while Glamour
        // Prism was cheapest on Jenova and silently left out.
        var prism = Item("Glamour Prism");
        var dye = Item("Dye"); dye.ItemId = 43;
        var ink = Item("Ink"); ink.ItemId = 44;
        var scans = new[]
        {
            Scan(prism, null, Offer(Cheap, 40, 100)),                         // only elsewhere
            Scan(dye, Offer(Home, 40, 200), Offer(Dearer, 40, 150)),          // cheaper elsewhere, bought here
            Scan(ink, Offer(Home, 40, 100), Offer(Dearer, 40, 100)),          // a tie is not "cheaper"
        };

        var route = ShoppingRoutePlanner.Build(scans, Home, 1_000, [99]);
        Assert.Equal("No travel needed among the worlds ticked in Settings > Buying.", route.Note);
        Assert.Equal([("Glamour Prism", Cheap), ("Dye", Dearer)], route.Unticked);
        Assert.Equal(["Glamour Prism"], route.LeftOut);

        var nothing = ShoppingRoutePlanner.Build([scans[0]], Home, 1_000, [99]);
        Assert.Empty(nothing.Stops);
        Assert.Equal("Nothing to buy on the worlds ticked in Settings > Buying.", nothing.Note);

        // With every world allowed, nothing is reported.
        var open = ShoppingRoutePlanner.Build(scans, Home, 1_000, []);
        Assert.Empty(open.Unticked!);
        Assert.Empty(open.LeftOut!);
    }

    [Fact]
    public void AWorldIsKeptWhenItIsTheOnlySourceForAnEntry()
    {
        // No home offer means no saving to measure; dropping the stop would make the item unbuyable.
        var item = Item("Dark Matter");
        var route = ShoppingRoutePlanner.Build([Scan(item, null, Offer(Cheap, 40, 200))], Home, 1_000_000, []);
        var stop = Assert.Single(route.Stops);
        Assert.Equal(Cheap, stop.WorldId);
        Assert.Empty(route.Skipped);
        Assert.True(route.Travels);

        // A world that only carries items available at home is still dropped on the threshold.
        var stocked = Item("Prism");
        var mixed = ShoppingRoutePlanner.Build(
            [Scan(item, null, Offer(Cheap, 40, 200)), Scan(stocked, Offer(Home, 40, 200), Offer(Dearer, 40, 199))],
            Home, 1_000, []);
        Assert.Equal([Home, Cheap], mixed.Stops.Select(s => s.WorldId).OrderBy(w => w == Home ? 0 : 1));
        Assert.Equal(Dearer, Assert.Single(mixed.Skipped).WorldId);
    }

    [Fact]
    public void NothingToBuyIsSaidPlainly()
    {
        var item = Item("Prism");
        var route = ShoppingRoutePlanner.Build([new ItemScan(item, 40, [], null, "No listing meets this entry's limits.")],
            Home, 1_000, []);
        Assert.Empty(route.Stops);
        Assert.Equal("Nothing to buy: no world offers these entries within their limits.", route.Note);
        Assert.False(route.Travels);
    }
}
