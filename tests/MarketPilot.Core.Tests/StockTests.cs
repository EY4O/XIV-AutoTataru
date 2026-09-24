using MarketPilot.Core.Game;
using Xunit;

namespace MarketPilot.Core.Tests;

public class StockTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly StockOptions All = new(true, true, 48);

    private static StockSnapshot Saddlebag(long ore, DateTimeOffset at) =>
        new(1, StockSnapshot.Saddlebag, 0, "Saddlebag", at, [new(5111, false, ore)]);

    private static StockSnapshot Retainer(ulong id, string name, long ore, DateTimeOffset at, bool hq = false) =>
        new(1, StockSnapshot.Retainer, id, name, at, [new(5111, hq, ore), new(10, false, 500)]);

    [Fact] public void Count_AddsBagsCrystalsSaddlebagAndFreshRetainers()
    {
        var stock = StockCount.Of(5111, false, bags: 10, crystals: 0,
            [Saddlebag(5, Now.AddDays(-3)), Retainer(7, "N'akin", 20, Now.AddHours(-2)), Retainer(8, "Pipi", 4, Now.AddHours(-1), hq: true)],
            All, Now);
        Assert.Equal(35, stock.Total);
        Assert.Equal(["Bags", "Saddlebag", "N'akin"], stock.Sources.Select(s => s.Label)); // HQ ore is another item
    }

    [Fact] public void Count_ShowsButExcludesStaleRetainers_AndSourcesSwitchedOff()
    {
        var stored = new[] { Saddlebag(5, Now), Retainer(7, "N'akin", 20, Now.AddHours(-49)) };
        var stale = StockCount.Of(5111, false, 1, 0, stored, All, Now);
        Assert.Equal(6, stale.Total);
        Assert.Contains("older than 48 h", stale.Sources.Single(s => s.Label == "N'akin").Excluded);

        var off = StockCount.Of(5111, false, 1, 0, stored, new(false, false, 1000), Now);
        Assert.Equal(1, off.Total);
        Assert.All(off.Sources.Where(s => s.Label != "Bags"), s => Assert.NotNull(s.Excluded));
    }

    [Fact] public void Count_CrystalsAreTheirOwnLiveSource()
    {
        var stock = StockCount.Of(10, false, 0, 250, [Retainer(7, "N'akin", 0, Now)], All, Now);
        Assert.Equal(750, stock.Total); // 250 in the crystal bag, 500 at the retainer
        Assert.Null(stock.Sources.Single(s => s.Label == "Crystals").At);
    }

    [Fact] public void StoredTotal_IsTheRunBaseline_WithoutLiveBags()
    {
        Assert.Equal(25, StockCount.StoredTotal(5111, false, [Saddlebag(5, Now), Retainer(7, "N'akin", 20, Now)], All, Now));
    }

    [Fact] public void Store_ReplacesPerOwner_PersistsAndDropsOldReadings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stock-{Guid.NewGuid():N}.json");
        try
        {
            var store = new StockStore(path, () => Now);
            store.Record(Retainer(7, "N'akin", 20, Now));
            store.Record(Retainer(7, "N'akin", 12, Now));
            store.Record(Saddlebag(5, Now));
            store.Record(Retainer(9, "Old", 1, Now.AddDays(-40)));
            Assert.True(store.Dirty);
            store.Save();
            Assert.False(store.Dirty);

            var loaded = new StockStore(path, () => Now);
            var readings = loaded.For(1);
            Assert.Equal(2, readings.Count); // the 40-day-old reading is dropped on load
            Assert.Equal(12, readings.Single(s => s.OwnerId == 7).Items.Single(i => i.ItemId == 5111).Quantity);
            Assert.Empty(loaded.For(2));

            loaded.Record(Saddlebag(5, Now.AddMinutes(1)));
            Assert.False(loaded.Dirty); // unchanged and recently written
            loaded.Record(Saddlebag(5, Now.AddMinutes(11)));
            Assert.True(loaded.Dirty);
        }
        finally { File.Delete(path); }
    }

    [Fact] public void Store_CorruptFileIsPreservedAndNeverOverwritten()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stock-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not json");
            var store = new StockStore(path, () => Now);
            Assert.NotNull(store.Error);
            store.Record(Saddlebag(5, Now));
            store.Save();
            Assert.Equal("{ not json", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }
}
