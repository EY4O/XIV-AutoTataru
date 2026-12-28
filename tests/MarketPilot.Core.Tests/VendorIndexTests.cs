using MarketPilot.Core.Vendors;
using Xunit;

namespace MarketPilot.Core.Tests;

public class VendorIndexTests
{
    // Shaped on the installed data: Yak Milk (12888) in shop 262987, reached by Vral (1027992) in the Crystarium (819).
    private static readonly VendorPlace Crystarium = new(819, "The Crystarium", -111.4f, -4.3f, 56.2f, true);
    private static readonly VendorPlace Limsa = new(129, "Limsa Lominsa Lower Decks", 1, 2, 3, true);
    private static readonly VendorPlace Instance = new(900, "Some Duty", 0, 0, 0, false);

    private static readonly Dictionary<uint, string> Names = new() { [1027992] = "Vral", [2] = "Merchant", [3] = "Ghost", [4] = "Questgiver" };

    private static VendorIndex Index() => VendorIndex.Build(
        [new(262987, 12888, false), new(262987, 4818, false), new(100, 5111, false), new(200, 5111, false),
         new(300, 4567, true), new(400, 12888, false)],
        [(1027992, 262987), (2, 100), (2, 200), (3, 100), (4, 300), (2, 999)],
        [(1027992, Crystarium), (2, Instance), (2, Limsa), (2, Limsa), (4, Limsa)],
        id => Names.GetValueOrDefault(id, "?"), item => item == 12888 ? 617u : 10u);

    [Fact] public void For_FindsTheNpcZoneAndPrice()
    {
        var offer = Assert.Single(Index().For(12888));
        Assert.Equal(("Vral", 819u, 617u, 262987u), (offer.NpcName, offer.Place.TerritoryId, offer.Price, offer.ShopId));
    }

    [Fact] public void For_OneOfferPerNpcAndZone_ReachableZonesFirst()
    {
        var ore = Index().For(5111);
        // Merchant sells it from two shops and stands in two zones (Limsa twice): two offers, Limsa first.
        Assert.Equal(["Limsa Lominsa Lower Decks", "Some Duty"], ore.Select(o => o.Place.Zone));
        Assert.All(ore, o => Assert.Equal("Merchant", o.NpcName)); // Ghost has no placement and is left out
    }

    [Fact] public void QuestGatedAndUnplacedShopsAreNotOffered()
    {
        var index = Index();
        Assert.Empty(index.For(4567));
        Assert.True(index.QuestOnly(4567));
        Assert.False(index.QuestOnly(12888));
        Assert.Null(index.GilPrice(4567)); // behind a quest: no price is shown for it
        Assert.Empty(index.For(999)); // shop 999 does not exist; shop 400 has no NPC
    }

    [Fact] public void LocationUnknown_WhenOnlyUnplacedNpcsSellIt()
    {
        var index = VendorIndex.Build([new(100, 5111, false), new(200, 777, false)], [(3, 100), (2, 200)],
            [(2, Limsa)], _ => "x", _ => 1);
        Assert.True(index.LocationUnknown(5111)); // only Ghost (3) sells it, and Ghost has no placement
        Assert.False(index.LocationUnknown(777));
        Assert.Single(index.For(777));
        Assert.Equal(1u, index.GilPrice(5111)); // the price is known even while the place is not
        Assert.Null(index.GilPrice(42));
        Assert.Contains(3u, index.Npcs); // unplaced sellers are still worth learning
    }

    [Fact] public void LearnedPositionsPlaceUnplacedNpcs_WithoutDuplicatingKnownZones()
    {
        var index = Index();
        var upperDecks = new VendorPlace(128, "Limsa Lominsa Upper Decks", 5, 6, 7, true);
        var learned = new Dictionary<uint, IReadOnlyList<VendorPlace>>
        {
            [3] = [upperDecks],      // Ghost, unplaced in the data, seen in game
            [2] = [Limsa],           // Merchant's Limsa spot is already known from the data
        };
        var ore = index.For(5111, learned);
        Assert.Equal(3, ore.Count);
        var ghost = ore.Single(o => o.NpcName == "Ghost");
        Assert.True(ghost.Learned);
        Assert.Equal(128u, ghost.Place.TerritoryId);
        Assert.Single(ore, o => o.NpcName == "Merchant" && o.Place.TerritoryId == 129);
        Assert.False(index.LocationUnknown(5111, learned));
    }
}
