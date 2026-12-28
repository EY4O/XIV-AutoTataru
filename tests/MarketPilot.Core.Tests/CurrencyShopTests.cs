using System.Text.Json;
using MarketPilot.Core.Config;
using MarketPilot.Core.Shops;
using MarketPilot.Core.Tasks;
using MarketPilot.Core.Vendors;
using Xunit;

namespace MarketPilot.Core.Tests;

/// <summary>Currency shops (M20a, D-125): cost resolution, the index, what an entry needs, and the run ledger.</summary>
public class CurrencyShopTests
{
    // Item ids as the installed game data has them (read 2026-11-28): Poetics 28, Mnemonics 49, Wolf Mark 25.
    private const uint Poetics = 28, Mnemonics = 49, WolfMark = 25, Scrip = 900, Gear = 5000, Materia = 5001;
    private static readonly Dictionary<uint, uint> Tomestones = new() { [1] = Poetics, [3] = Mnemonics };
    private static uint ScripItem(uint index) => index == 2 ? Scrip : 0;

    private static ShopEntry Entry(uint shop, int index, uint item, params ShopCost[] costs) =>
        new(shop, index, "Shop " + shop, item, false, 1, costs);

    private static readonly VendorPlace Idyllshire = new(478, "Idyllshire", 1, 2, 3, true);
    private static readonly VendorPlace NoTeleport = new(131, "Steps of Thal", 4, 5, 6, false);

    [Fact]
    public void AnItemCostIsTheItemItself()
    {
        var (costs, why) = ShopCosts.Resolve(Entry(1, 0, Gear, new ShopCost(ShopCosts.Item, WolfMark, 350)), Tomestones, ScripItem);
        Assert.Null(why);
        Assert.Equal([new CurrencyAmount(WolfMark, 350)], costs);
    }

    [Fact]
    public void ATomestoneCostIsAnIndexThatTheSheetNames()
    {
        // In the game data the cost id 1 reads as the item "Gil"; it is the Tomestones row for Poetics.
        var (costs, why) = ShopCosts.Resolve(Entry(1, 0, Gear, new ShopCost(ShopCosts.Tomestone, 1, 345)), Tomestones, ScripItem);
        Assert.Null(why);
        Assert.Equal([new CurrencyAmount(Poetics, 345)], costs);
    }

    [Fact]
    public void AnUnknownTomestoneIndexIsRefusedNotGuessed()
    {
        var (costs, why) = ShopCosts.Resolve(Entry(1, 0, Gear, new ShopCost(ShopCosts.Tomestone, 2, 350)), Tomestones, ScripItem);
        Assert.Null(costs);
        Assert.Contains("Tomestone index 2", why);
    }

    [Fact]
    public void AScripCostUsesTheGameLayersAnswerAndIsRefusedWithoutOne()
    {
        var known = ShopCosts.Resolve(Entry(1, 0, Materia, new ShopCost(ShopCosts.Scrip, 2, 500)), Tomestones, ScripItem);
        Assert.Equal([new CurrencyAmount(Scrip, 500)], known.Costs);

        var unknown = ShopCosts.Resolve(Entry(1, 0, Materia, new ShopCost(ShopCosts.Scrip, 4, 500)), Tomestones, ScripItem);
        Assert.Null(unknown.Costs);
        Assert.Contains("scrip for index 4", unknown.Unsupported);
    }

    [Fact]
    public void OneCostThatIsNotUnderstoodMakesTheWholeRowUnsupported()
    {
        // 88 installed costs have type 1; nobody has proved what it means, so nothing is approved against it.
        var (costs, why) = ShopCosts.Resolve(Entry(1, 0, Gear,
            new ShopCost(ShopCosts.Item, WolfMark, 10), new ShopCost(1, 7612, 2)), Tomestones, ScripItem);
        Assert.Null(costs);
        Assert.Contains("Cost type 1", why);
    }

    [Fact]
    public void NoCostAndACollectableCostAreUnsupported()
    {
        Assert.NotNull(ShopCosts.Resolve(Entry(1, 0, Gear), Tomestones, ScripItem).Unsupported);
        Assert.NotNull(ShopCosts.Resolve(Entry(1, 0, Gear, new ShopCost(ShopCosts.Item, WolfMark, 1, Collectability: 400)),
            Tomestones, ScripItem).Unsupported);
    }

    [Fact]
    public void SeveralCostsAreKeptAndTheSameCurrencyTwiceAddsUp()
    {
        var (costs, _) = ShopCosts.Resolve(Entry(1, 0, Gear, new ShopCost(ShopCosts.Item, WolfMark, 5),
            new ShopCost(ShopCosts.Tomestone, 1, 100), new ShopCost(ShopCosts.Item, WolfMark, 3)), Tomestones, ScripItem);
        Assert.Equal([new CurrencyAmount(WolfMark, 8), new CurrencyAmount(Poetics, 100)], costs);
    }

    private static CurrencyShopIndex Index() => CurrencyShopIndex.Build(
        [
            Entry(10, 0, Gear, new ShopCost(ShopCosts.Tomestone, 1, 345)),
            Entry(10, 1, Materia, new ShopCost(ShopCosts.Tomestone, 1, 200)),
            Entry(11, 0, Materia, new ShopCost(ShopCosts.Scrip, 2, 500)),
            Entry(99, 0, Gear, new ShopCost(ShopCosts.Item, WolfMark, 1)),   // a test shop: no NPC opens it
        ],
        [(700, 10), (701, 10), (702, 11)],
        [(700, Idyllshire), (702, NoTeleport)],
        npc => "Npc" + npc);

    [Fact]
    public void TheIndexListsEveryExchangeForAnItemAndLeavesOutShopsNoNpcOpens()
    {
        var index = Index();
        Assert.True(index.Sells(Gear));
        Assert.Equal([10u], index.For(Gear).Select(e => e.ShopId));            // shop 99 has no NPC
        Assert.Equal([10u, 11u], index.For(Materia).Select(e => e.ShopId));    // two offers: the player must choose
        Assert.Equal(2, index.ShopCount);
        Assert.Equal(new HashSet<uint> { 700, 701, 702 }, index.NpcIds);
        Assert.False(index.Sells(12345));
    }

    [Fact]
    public void NpcsComeWithTheirPlacesAndAPositionSeenInGameFillsTheGap()
    {
        var index = Index();
        var before = index.NpcsFor(10);
        Assert.Equal(["Npc700", "Npc701"], before.Select(n => n.Name));         // the placed one first
        Assert.Empty(before[1].Places);

        var learned = new Dictionary<uint, IReadOnlyList<VendorPlace>> { [701] = [NoTeleport] };
        var after = index.NpcsFor(10, learned).Single(n => n.NpcId == 701);
        Assert.Equal(NoTeleport, Assert.Single(after.Places));
        Assert.True(after.Learned);
    }

    [Fact]
    public void ASavedExchangeIsFoundAgainAfterARowMovesButNeverGuessedBetweenTwo()
    {
        var index = Index();
        Assert.Equal(1, index.Find(10, 1, Materia, false)!.Index);
        Assert.Equal(1, index.Find(10, 7, Materia, false)!.Index);   // the row moved: the shop's one Materia row
        Assert.Null(index.Find(10, 0, Materia, true));               // no HQ row
        Assert.Null(index.Find(55, 0, Gear, false));                 // the shop is gone

        var twoRows = CurrencyShopIndex.Build(
            [Entry(10, 0, Gear, new ShopCost(ShopCosts.Tomestone, 1, 345)), Entry(10, 1, Gear, new ShopCost(ShopCosts.Item, WolfMark, 9))],
            [(700, 10)], [], npc => "Npc");
        Assert.Null(twoRows.Find(10, 5, Gear, false));               // two candidates: the player picks again
    }

    [Fact]
    public void NeedCountsWholeExchangesAndSaysWhatIsMissing()
    {
        var costs = new[] { new CurrencyAmount(Poetics, 345) };
        var need = CurrencyNeed.For(4, 1, costs, _ => 900);
        Assert.Equal(4, need.Exchanges);
        Assert.Equal([new CurrencyAmount(Poetics, 1_380)], need.Total);
        Assert.Equal([new CurrencyAmount(Poetics, 480)], need.Short);
        Assert.Equal(2, need.Affordable);

        var enough = CurrencyNeed.For(2, 1, costs, _ => 900);
        Assert.Empty(enough.Short);
        Assert.Equal(2, enough.Affordable);                          // never more than is wanted
    }

    [Fact]
    public void AnExchangeThatGivesSeveralUnitsIsRoundedUp()
    {
        var need = CurrencyNeed.For(7, 3, [new CurrencyAmount(Scrip, 50)], _ => 1_000);
        Assert.Equal(3, need.Exchanges);                             // 9 units for 7 wanted
        Assert.Equal([new CurrencyAmount(Scrip, 150)], need.Total);
    }

    [Fact]
    public void WithTwoCurrenciesTheScarcerOneDecidesWhatIsAffordable()
    {
        var need = CurrencyNeed.For(5, 1, [new CurrencyAmount(WolfMark, 10), new CurrencyAmount(Poetics, 100)],
            id => id == WolfMark ? 1_000 : 250);
        Assert.Equal(2, need.Affordable);
        Assert.Equal([new CurrencyAmount(Poetics, 250)], need.Short);
    }

    [Fact]
    public void NothingWantedNeedsNothing()
    {
        var need = CurrencyNeed.For(0, 1, [new CurrencyAmount(Poetics, 345)], _ => 0);
        Assert.Equal(0, need.Exchanges);
        Assert.Empty(need.Total);
        Assert.Empty(need.Short);
    }

    [Fact]
    public void TheLedgerNeverPassesAnApprovedTotal()
    {
        var ledger = new CurrencyLedger(new Dictionary<uint, uint> { [Poetics] = 700 });
        var cost = new[] { new CurrencyAmount(Poetics, 345) };
        Assert.True(ledger.Fits(cost));
        ledger.Reserve(cost);
        ledger.Reserve(cost);
        Assert.Equal(690ul, ledger.Spent(Poetics));
        Assert.Equal(10ul, ledger.Left(Poetics));
        Assert.False(ledger.Fits(cost));
        Assert.Throws<InvalidOperationException>(() => ledger.Reserve(cost));
        Assert.Equal(690ul, ledger.Spent(Poetics));                  // a refused exchange reserves nothing
    }

    [Fact]
    public void ACurrencyThatWasNotApprovedCannotBeSpent()
    {
        var ledger = new CurrencyLedger(new Dictionary<uint, uint> { [Poetics] = 700 });
        Assert.False(ledger.Fits([new CurrencyAmount(Poetics, 100), new CurrencyAmount(WolfMark, 1)]));
        Assert.False(ledger.Fits([]));
        Assert.Equal(0ul, ledger.Left(WolfMark));
    }

    [Fact]
    public void MarketScansAndRunsNeverSeeACurrencyEntry()
    {
        var settings = new BuyingSettings();
        settings.Items.Add(new BuyItem { ItemId = 1, Name = "Ore", Quantity = 5 });
        settings.Items.Add(new BuyItem { ItemId = Gear, Name = "Helm", Quantity = 1, Source = BuySource.CurrencyShop, ShopId = 10 });
        settings.Items.Add(new BuyItem { ItemId = Materia, Name = "Materia", Quantity = 2, Source = BuySource.CurrencyShop, ShopId = 11, Enabled = false });

        Assert.Equal(["Ore"], BuyEntries.Merge(settings).Select(m => m.Item.Name));
        Assert.Equal(["Helm"], BuyEntries.CurrencyShop(settings).Select(i => i.Name));   // the switched-off one is left out
    }

    [Fact]
    public void AnEntrySavedBeforeCurrencyShopsLoadsAsAMarketEntry()
    {
        var old = JsonSerializer.Deserialize<BuyItem>("{\"ItemId\":42,\"Name\":\"Ore\",\"Quantity\":3}")!;
        Assert.Equal(BuySource.Market, old.Source);
        Assert.Equal(0u, old.ShopId);

        var saved = JsonSerializer.Deserialize<BuyItem>(JsonSerializer.Serialize(
            new BuyItem { ItemId = Gear, Source = BuySource.CurrencyShop, ShopId = 10, ShopEntry = 3 }))!;
        Assert.Equal((BuySource.CurrencyShop, 10u, 3), (saved.Source, saved.ShopId, saved.ShopEntry));
    }
}
