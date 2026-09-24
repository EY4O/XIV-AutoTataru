using MarketPilot.Core.Game;
using Xunit;

namespace MarketPilot.Core.Tests;

public class RetainerStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-22T06:00:00Z");
    private static RetainerListing Listing(string name, ulong retainer, uint slot) =>
        new(42, name, false, 33, 3000, retainer, "N'akin", slot, Now, Now);

    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"mp-retainers-{Guid.NewGuid():N}.json");

    [Fact]
    public void RosterAndListingsRoundTripAcrossReload()
    {
        var path = TempPath();
        try
        {
            var store = new RetainerStore(path, () => Now);
            store.UpdateRoster(7, [(1, "N'akin", true, 812_340, 0), (2, "Pipi-o-the-brook", true, 422_227, 0), (3, "Mira'oi", false, 0, 0)]);
            store.UpdateListings(new RetainerSnapshot(7, 1, "N'akin", "Gilgamesh", Now, [Listing("Caramel Popcorn", 1, 0)], 0));
            Assert.True(store.Dirty);
            store.Save();
            Assert.False(store.Dirty);

            var loaded = new RetainerStore(path, () => Now.AddHours(2));
            var rows = loaded.For(7);
            Assert.Equal(["N'akin", "Pipi-o-the-brook", "Mira'oi"], rows.Select(r => r.Name));
            Assert.Equal(812_340u, rows[0].Gil);
            Assert.Single(rows[0].Listings);
            Assert.Equal(Now, rows[0].ListingsObservedAt);
            Assert.Empty(loaded.For(8));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void RosterIsAuthoritativeAndOnlyRealChangesMarkDirty()
    {
        var path = TempPath();
        try
        {
            var store = new RetainerStore(path, () => Now);
            store.UpdateRoster(7, [(1, "N'akin", true, 100, 0), (2, "Pipi-o-the-brook", true, 200, 0)]);
            store.Save();
            store.UpdateRoster(7, [(1, "N'akin", true, 100, 0), (2, "Pipi-o-the-brook", true, 200, 0)]);
            Assert.False(store.Dirty); // same values: no rewrite every frame
            store.UpdateRoster(7, [(1, "N'akin", true, 150, 0)]);
            Assert.True(store.Dirty);
            Assert.Equal(["N'akin"], store.For(7).Select(r => r.Name)); // dismissed retainer removed
            Assert.Equal(150u, store.For(7)[0].Gil);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CorruptFileIsPreservedAndNotOverwritten()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ not json");
            var store = new RetainerStore(path, () => Now);
            Assert.NotNull(store.Error);
            store.UpdateRoster(7, [(1, "N'akin", true, 100, 0)]);
            store.Save();
            Assert.Equal("{ not json", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OldEntriesArePrunedOnLoad()
    {
        var path = TempPath();
        try
        {
            var store = new RetainerStore(path, () => Now);
            store.UpdateRoster(7, [(1, "N'akin", true, 100, 0)]);
            store.Save();
            Assert.Empty(new RetainerStore(path, () => Now.AddDays(31)).For(7));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FilterMatchesRetainerOrItemAndHidesUnavailableOnRequest()
    {
        var records = new[]
        {
            new RetainerRecord(7, 1, "N'akin", 0, true, 812_340, 2, Now, [Listing("Caramel Popcorn", 1, 0), Listing("Wind-up Golbez", 1, 1)], Now),
            new RetainerRecord(7, 2, "Pipi-o-the-brook", 1, true, 422_227, 0, Now, [], Now),
            new RetainerRecord(7, 3, "Mira'oi", 2, false, 0, 0, Now, [], null),
        };
        Assert.Equal(3, RetainerView.Filter(records, "", true).Count);
        Assert.Equal(2, RetainerView.Filter(records, "", false).Count);
        var byItem = Assert.Single(RetainerView.Filter(records, "golbez", true));
        Assert.True(byItem.MatchedItem);
        var byName = Assert.Single(RetainerView.Filter(records, "pipi", true));
        Assert.False(byName.MatchedItem);

        var totals = RetainerView.Summarize(records);
        Assert.Equal(new RetainerView.Totals(2, 3, 2, 1_234_567), totals);
    }

    [Fact]
    public void BadgeRanksLowestAtFloorAndOver()
    {
        Assert.Equal(RetainerView.Standing.Unknown, RetainerView.Evaluate(2998, false, 2999, 2800).Standing);
        Assert.Equal(RetainerView.Standing.Lowest, RetainerView.Evaluate(2998, true, 2999, 2800).Standing);
        Assert.Equal(RetainerView.Standing.Lowest, RetainerView.Evaluate(2998, true, null, 2800).Standing);
        Assert.Equal(RetainerView.Standing.Lowest, RetainerView.Evaluate(2999, true, 2999, 2800).Standing); // tie
        var over = RetainerView.Evaluate(3100, true, 2999, 2800);
        Assert.Equal((RetainerView.Standing.Over, 101UL), (over.Standing, over.Over));
        Assert.Equal("+101 over", over.ToString());
        var floor = RetainerView.Evaluate(3000, true, 2999, 3000);
        Assert.Equal(RetainerView.Standing.AtFloor, floor.Standing);
        var sorted = new[] { over, floor, RetainerView.Evaluate(1, true, 5, null), RetainerView.Evaluate(1, false, null, null) }
            .OrderBy(b => b).Select(b => b.Standing);
        Assert.Equal([RetainerView.Standing.Lowest, RetainerView.Standing.AtFloor, RetainerView.Standing.Over, RetainerView.Standing.Unknown], sorted);
    }

    [Fact]
    public void QuotesPersistKeepNewestAndOldFilesStillLoad()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{\"Version\":1,\"Retainers\":[]}"); // file from before quotes existed
            var store = new RetainerStore(path, () => Now);
            Assert.Null(store.Error);
            store.UpdateQuote(new(42, false, 2999, Now));
            store.UpdateQuote(new(42, false, 3500, Now.AddMinutes(-5))); // older: ignored
            store.Save();
            Assert.Equal(2999, new RetainerStore(path, () => Now).Quote(42, false)!.LowestCompetitor);
            Assert.Null(new RetainerStore(path, () => Now).Quote(42, true));
        }
        finally { File.Delete(path); }
    }
}
