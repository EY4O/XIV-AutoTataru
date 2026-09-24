using MarketPilot.Core.Game;
using MarketPilot.Core.Pricing;
using Xunit;

namespace MarketPilot.Core.Tests;

public class MarketRecordsTests
{
    [Fact]
    public void ScanChat_MatchesRequestedConciseFormat()
    {
        Assert.Equal(" — Gilgamesh; Lowest listing 189,972 | Latest sale 125,048 gil/unit | " +
            "Currently 9 listings, 20 returned sales (matching quality).", new MarketScan(189972, 125048, 9, 20).ChatSummary("Gilgamesh"));
    }

    [Fact]
    public void SaleNotice_UsesVerifiedParameters_HqAndNetProceeds()
    {
        var time = DateTimeOffset.UtcNow;
        var sale = SaleNotice.Decode(745, [1, 1_000_042, 99, 12345, 18810], 7, "Gilgamesh", time, id => id == 42 ? "Example" : null);
        Assert.NotNull(sale);
        Assert.Equal(42u, sale.ItemId);
        Assert.True(sale.Hq);
        Assert.Equal(99, sale.Quantity);
        Assert.Equal(18810, sale.NetTotal);
        Assert.Equal(190, sale.NetUnitPrice);
        Assert.Equal(time, sale.ReceivedAt);
        Assert.Equal(7ul, sale.CharacterId);
    }

    [Fact]
    public void SingleSaleVariant_DoesNotUseUnreferencedQuantityParameter()
    {
        var sale = SaleNotice.Decode(748, [1, 42, 0, 0, 95], 7, "Gilgamesh", DateTimeOffset.UtcNow, _ => "Example");
        Assert.NotNull(sale);
        Assert.Equal(1, sale.Quantity);
        Assert.False(sale.Hq);
    }

    [Theory]
    [InlineData(384, 42, 1, 95, 7)]
    [InlineData(6082, 42, 1, 95, 7)]
    [InlineData(745, 0, 1, 95, 7)]
    [InlineData(745, 2000042, 1, 95, 7)]
    [InlineData(745, 42, 0, 95, 7)]
    [InlineData(745, 42, 1, -1, 7)]
    [InlineData(745, 42, 1, 95, 0)]
    public void UnknownOrInvalidNotices_AreNotInventedSales(uint kind, int raw, int quantity, int total, ulong character)
    {
        Assert.Null(SaleNotice.Decode(kind, [1, raw, quantity, 0, total], character, "Gilgamesh", DateTimeOffset.UtcNow, _ => "Example"));
    }

    [Fact]
    public void MissingParametersOrUnknownItems_AreRejected()
    {
        Assert.Null(SaleNotice.Decode(745, [1, 42], 7, "Gilgamesh", DateTimeOffset.UtcNow, _ => "Example"));
        Assert.Null(SaleNotice.Decode(745, [1, 42, 1, 0, 95], 7, "Gilgamesh", DateTimeOffset.UtcNow, _ => null));
    }

    [Fact]
    public void Summary_IsQuantityWeighted_AndSeparatesQuality()
    {
        var now = DateTimeOffset.UtcNow;
        var summaries = SaleSummary.From([
            new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 1, 100, now),
            new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 9, 1800, now.AddMinutes(1)),
            new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", true, 2, 600, now),
        ]);
        var nq = Assert.Single(summaries, s => !s.Hq);
        Assert.Equal(10, nq.Quantity);
        Assert.Equal(1900, nq.NetTotal);
        Assert.Equal(190, nq.AverageNetPrice);
        Assert.Equal(now.AddMinutes(1), nq.LastSeen);
        Assert.Equal(300, Assert.Single(summaries, s => s.Hq).AverageNetPrice);
    }

    [Fact]
    public void History_RoundTripsAndPreservesIdenticalRealSaleNotices()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MarketPilot-tests-" + Guid.NewGuid());
        var path = Path.Combine(directory, "sale-history.json");
        try
        {
            var store = new SaleHistoryStore(path);
            var sale = new SaleRecord(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", true, 3, 285, DateTimeOffset.UtcNow);
            store.Add(sale);
            store.Add(sale with { Id = Guid.NewGuid(), CharacterId = 8 });
            Assert.Null(store.Error);
            var loaded = new SaleHistoryStore(path);
            Assert.Equal(2, loaded.Sales.Count);
            Assert.Equal(sale, loaded.Sales[0]);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public void History_KeepsOnlyThePeriodThePlayerChose()
    {
        // D-109: 0 keeps everything; N keeps the last N days, and a sale removed is not read back from the window.
        var path = Path.Combine(Path.GetTempPath(), "MarketPilot-keep-" + Guid.NewGuid() + ".json");
        var now = DateTimeOffset.Parse("2026-09-23T12:00:00Z");
        SaleRecord Sale(int daysAgo) => new(Guid.NewGuid(), 7, "Homeworld", 42, "Example", false, 1, 95, now.AddDays(-daysAgo));
        try
        {
            var store = new SaleHistoryStore(path);
            foreach (var days in new[] { 1, 29, 31, 400 }) store.Add(Sale(days));
            Assert.Equal(0, store.Prune(now));                  // 0: keep forever
            Assert.Equal(4, store.Sales.Count);

            store.KeepDays = 30;
            Assert.Equal(2, store.Prune(now));
            Assert.Equal(2, new SaleHistoryStore(path).Sales.Count); // saved
            Assert.Equal(0, store.Prune(now));

            // A retainer's window still lists a sale from 40 days ago: it is not imported again.
            var old = new RetainerHistoryRow(42, "Example", false, 1, 95, now.AddDays(-40), "Buyer");
            var recent = old with { SoldAt = now.AddDays(-2) };
            Assert.Equal(1, store.ImportWindow(7, "Homeworld", 1, "Retainer", [old, recent], now));
            Assert.Equal(3, store.Sales.Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void History_ThatFailedToLoadIsNeverPruned()
    {
        var path = Path.Combine(Path.GetTempPath(), "MarketPilot-keep-" + Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, "corrupt");
            var store = new SaleHistoryStore(path) { KeepDays = 1 };
            Assert.Equal(0, store.Prune(DateTimeOffset.UtcNow.AddYears(5)));
            Assert.Equal("corrupt", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("{\"Version\":99,\"Sales\":[]}")]
    [InlineData("{\"Version\":1,\"Sales\":[null]}")]
    public void UnreadableHistory_IsPreservedEvenWhenNewSalesArrive(string original)
    {
        var path = Path.Combine(Path.GetTempPath(), "MarketPilot-history-" + Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, original);
            var store = new SaleHistoryStore(path);
            Assert.NotNull(store.Error);
            store.Add(new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 1, 95, DateTimeOffset.UtcNow));
            Assert.Single(store.Sales);
            Assert.Equal(original, File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Snapshot_MatchesLaggingOrObservedNativeCount()
    {
        var listing = new RetainerListing(1, "x", false, 1, 10, 7, "N'akin", 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var snapshot = new RetainerSnapshot(1, 7, "N'akin", "Gilgamesh", DateTimeOffset.UnixEpoch, [listing, listing with { Slot = 1 }], 0);
        Assert.True(snapshot.Matches(0)); Assert.True(snapshot.Matches(2)); Assert.False(snapshot.Matches(1));
    }
}
