using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class ShoppingScanTests
{
    private const int Home = 63;

    private static MarketSnapshot Snapshot(params MarketListing[] listings) =>
        new("Aether", DateTimeOffset.UnixEpoch, new() { ItemID = 42, LastUploadTime = 0, Listings = listings });

    private static MarketListing Listing(int world, int quantity, int price, bool hq = false) =>
        new(price, quantity, hq, WorldID: world);

    private static BuyItem Item() => new()
    {
        ItemId = 42, Name = "Example", Quantity = 40, MaxUnitPrice = 300, AllowOvershoot = true,
    };

    [Fact]
    public void ScanRanksWorldsByUnitCostAndReportsTheSavingAgainstHome()
    {
        var scan = ShoppingScan.Scan(Item(), 40, Snapshot(
            Listing(Home, 40, 200),      // home: 8,000 plus 400 tax
            Listing(21, 40, 150),        // cheaper world: 6,000 plus 300 tax
            Listing(30, 40, 260)), 1_000_000, Home);

        Assert.Null(scan.Note);
        Assert.Equal(21, scan.Best!.WorldId);
        Assert.Equal(40, scan.Best.Units);
        Assert.Equal(6_300ul, scan.Best.Total);
        Assert.Equal(Home, scan.Home!.WorldId);
        Assert.Equal(8_400ul, scan.Home.Total);
        Assert.Equal(2_100, scan.Saving);
        Assert.Equal([21, Home, 30], scan.Offers.Select(o => o.WorldId));
    }

    [Fact]
    public void ScanAppliesTheEntrysOwnRules()
    {
        var item = Item();
        item.MaxUnitPrice = 180; // the home listing is above the ceiling, so home offers nothing
        var scan = ShoppingScan.Scan(item, 40, Snapshot(Listing(Home, 40, 200), Listing(21, 40, 150)), 1_000_000, Home);
        Assert.Null(scan.Home);
        Assert.Equal(21, scan.Best!.WorldId);
        Assert.Null(scan.Saving); // nothing to compare against

        // Quality is respected: an HQ-only entry ignores NQ listings.
        item.MaxUnitPrice = 300; item.Hq = true;
        Assert.Equal("No listing meets this entry's ceiling and budget.",
            ShoppingScan.Scan(item, 40, Snapshot(Listing(21, 40, 150)), 1_000_000, Home).Note);

        // Whole stacks and the overshoot allowance still apply: 99 is more than twice the 40 wanted.
        item.Hq = false;
        Assert.Equal("No listing meets this entry's ceiling and budget.",
            ShoppingScan.Scan(item, 40, Snapshot(Listing(21, 99, 150)), 1_000_000, Home).Note);
    }

    [Fact]
    public void ScanReportsWhyItCannotAdvise()
    {
        var item = Item();
        Assert.Equal("Already satisfied.", ShoppingScan.Scan(item, 0, Snapshot(Listing(21, 40, 150)), 1_000, Home).Note);
        Assert.Equal("Universalis has no listings for this item.", ShoppingScan.Scan(item, 40, Snapshot(), 1_000, Home).Note);
        Assert.Contains("data-centre scope",
            ShoppingScan.Scan(item, 40, Snapshot(new MarketListing(150, 40, false)), 1_000, Home).Note);
        item.Enabled = false;
        Assert.Equal("Disabled.", ShoppingScan.Scan(item, 40, Snapshot(Listing(21, 40, 150)), 1_000, Home).Note);
    }

    [Fact]
    public void ATrollListingDoesNotBreakTheScanOrTheListedWorlds()
    {
        // A-001: 20 × 999,999,999 overflowed int, and the OverflowException sank the whole scan.
        var troll = new[] { Listing(21, 40, 150), Listing(30, 20, 999_999_999), Listing(30, 9_999, 999_999_999) };
        var scan = ShoppingScan.Scan(Item(), 40, Snapshot(troll), 1_000_000, Home);
        Assert.Equal(21, Assert.Single(scan.Offers).WorldId);

        var unlimited = Item(); unlimited.MaxUnitPrice = 0;   // no ceiling: every stack is priced
        Assert.Equal(21, Assert.Single(ShoppingScan.Scan(unlimited, 40, Snapshot(troll), uint.MaxValue, Home).Offers).WorldId);

        var listed = WorldListings.From(troll, false, 0, null);
        Assert.Equal([21, 30], listed.Worlds.Order());
        Assert.Equal(20_999_999_979ul, listed.Stacks[30].Min(s => s.Total));   // 20 × 999,999,999 + 5%, no wrap
    }

    [Fact]
    public void ScanNeverPlansAListingTheRunWouldRefuseForAnNpcPrice()
    {
        // D-104, 21:10 live: Yak Milk was routed to Gilgamesh at market prices above Vral's 617, and the run then skipped it.
        var item = Item();
        item.MaxUnitPrice = 1_000;
        var snapshot = Snapshot(Listing(Home, 40, 650), Listing(21, 10, 400), Listing(21, 30, 700));
        var scan = ShoppingScan.Scan(item, 40, snapshot, 1_000_000, Home, npcPrice: 617);

        var only = Assert.Single(scan.Offers);                 // home has nothing cheaper than the NPC
        Assert.Equal(21, only.WorldId);
        Assert.Equal(10, only.Units);                          // the 700 stack is dearer than the NPC too
        Assert.Null(scan.Home);
        // Compared per unit with tax, as the run does: 587 + 5% is under 617, 588 + 5% is not.
        Assert.Single(ShoppingScan.Scan(item, 40, Snapshot(Listing(Home, 40, 587)), 1_000_000, Home, npcPrice: 617).Offers);
        Assert.Empty(ShoppingScan.Scan(item, 40, Snapshot(Listing(Home, 40, 588)), 1_000_000, Home, npcPrice: 617).Offers);
    }
}
