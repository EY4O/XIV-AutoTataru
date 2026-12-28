using System.Text.Json;
using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class BuyGroupTests
{
    private static BuyItem Ore(Guid? group = null, int quantity = 10, uint ceiling = 100, uint budget = 1000, bool stock = false) =>
        new() { ItemId = 5111, Name = "Iron Ore", Quantity = quantity, MaxUnitPrice = ceiling, MaxSpend = budget,
            KeepInStock = stock, GroupId = group };

    [Fact] public void Active_RequiresEntryAndGroupOn_AndIgnoresMissingGroups()
    {
        var group = new BuyGroup { Name = "Tinctures" };
        var settings = new BuyingSettings { Groups = [group] };
        var grouped = Ore(group.Id);
        Assert.True(settings.Active(grouped));
        group.Enabled = false;
        Assert.False(settings.Active(grouped));
        Assert.True(settings.Active(Ore()));
        Assert.True(settings.Active(Ore(Guid.NewGuid()))); // a deleted group leaves the entry ungrouped, not lost
        Assert.False(settings.Active(new BuyItem { Enabled = false }));
    }

    [Fact] public void Merge_LoneEntryIsUsedAsIs()
    {
        var item = Ore();
        var only = Assert.Single(BuyEntries.Merge(new BuyingSettings { Items = [item] }));
        Assert.Same(item, only.Item);
        Assert.Null(only.Conflict);
    }

    [Fact] public void Merge_OneOffQuantitiesAddUp_AndStrictestLimitsWin()
    {
        var a = new BuyGroup { Name = "A" }; var b = new BuyGroup { Name = "B" };
        var first = Ore(a.Id, 10, ceiling: 120, budget: 1000);
        var second = Ore(b.Id, 5, ceiling: 90, budget: 600);
        second.AllowOvershoot = true;
        var m = Assert.Single(BuyEntries.Merge(new BuyingSettings { Groups = [a, b], Items = [first, second] }));
        Assert.Equal(2, m.Sources.Count);
        Assert.Equal(first.Id, m.Item.Id);
        Assert.Equal(15, m.Item.Quantity);
        Assert.Equal(90u, m.Item.MaxUnitPrice);
        Assert.Equal(1600u, m.Item.MaxSpend);
        Assert.False(m.Item.AllowOvershoot); // only when every entry allows it
        Assert.False(m.Item.KeepInStock);
    }

    [Fact] public void Merge_StockLevelsTakeTheHighest()
    {
        var m = Assert.Single(BuyEntries.Merge(new BuyingSettings
            { Items = [Ore(quantity: 50, stock: true), Ore(quantity: 30, stock: true)] }));
        Assert.True(m.Item.KeepInStock);
        Assert.Equal(50, m.Item.Quantity);
    }

    [Fact] public void Merge_ZeroLimitNeverLoosensAnother()
    {
        var m = Assert.Single(BuyEntries.Merge(new BuyingSettings
            { Items = [Ore(ceiling: 0, budget: 0), Ore(ceiling: 80, budget: 500)] }));
        Assert.Equal(80u, m.Item.MaxUnitPrice);
        Assert.Equal(500u, m.Item.MaxSpend);
        Assert.False(m.Item.Unlimited);

        var open = Assert.Single(BuyEntries.Merge(new BuyingSettings
            { Items = [Ore(ceiling: 0, budget: 0), Ore(ceiling: 0, budget: 0)] }));
        Assert.True(open.Item.Unlimited);
    }

    [Fact] public void Merge_MixedStockAndOneOffIsAConflict()
    {
        var m = Assert.Single(BuyEntries.Merge(new BuyingSettings { Items = [Ore(stock: true), Ore()] }));
        Assert.NotNull(m.Conflict);
    }

    [Fact] public void Merge_SkipsInactiveEntries_AndKeepsQualitiesApart()
    {
        var off = new BuyGroup { Name = "Off", Enabled = false };
        var hq = Ore(); hq.Hq = true;
        var merged = BuyEntries.Merge(new BuyingSettings { Groups = [off], Items = [Ore(), Ore(off.Id), hq] });
        Assert.Equal(2, merged.Count);
        Assert.All(merged, m => Assert.Single(m.Sources));
    }

    [Fact] public void Merge_CombinedQuantityOutOfRangeNamesTheTotal()
    {
        var m = Assert.Single(BuyEntries.Merge(new BuyingSettings { Items = [Ore(quantity: 6000), Ore(quantity: 6000)] }));
        Assert.Contains($"{12_000:N0}", m.Conflict);
        Assert.Null(Assert.Single(BuyEntries.Merge(new BuyingSettings { Items = [Ore(quantity: 6000), Ore(quantity: 3999)] })).Conflict);
    }

    [Fact] public void Settings_OldFilesLoadUngrouped_AndGroupsRoundTrip()
    {
        // A version 1 file has no Groups and no GroupId.
        const string old = """{"Enabled":true,"Items":[{"ItemId":5111,"Name":"Iron Ore","Quantity":3}]}""";
        var loaded = JsonSerializer.Deserialize<BuyingSettings>(old)!;
        Assert.Empty(loaded.Groups);
        var entry = Assert.Single(loaded.Items);
        Assert.Null(entry.GroupId);
        Assert.True(loaded.Active(entry));

        var group = new BuyGroup { Name = "Tinctures", Source = "Teamcraft", ImportedAt = DateTimeOffset.UnixEpoch };
        entry.GroupId = group.Id;
        loaded.Groups.Add(group);
        var again = JsonSerializer.Deserialize<BuyingSettings>(JsonSerializer.Serialize(loaded))!;
        var roundTripped = Assert.Single(again.Groups);
        Assert.Equal(group.Id, roundTripped.Id);
        Assert.Equal("Teamcraft", roundTripped.Source);
        Assert.Equal(group.Id, Assert.Single(again.Items).GroupId);
    }
}
