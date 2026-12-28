using MarketPilot.Core.Config;
using Xunit;

namespace MarketPilot.Core.Tests;

public class SellItemTests
{
    private static SellItem Valid() => new() { ItemId = 5057, ItemName = "Iron Ingot", MinPrice = 100 };

    [Fact]
    public void CreateDefault_UsesFullStackAndHoverQuality()
    {
        var hq = SellItem.CreateDefault(5057, "Iron Ingot", isHq: true, maxStackSize: 999);
        Assert.Equal(99, hq.StackSize); // market board maximum per listing
        Assert.Equal(ItemQuality.HqOnly, hq.Quality);
        Assert.Null(hq.MinPrice);
        Assert.True(hq.Enabled);
        Assert.Equal(1, hq.MaxListings);

        var nq = SellItem.CreateDefault(1, "Gear", isHq: false, maxStackSize: 1);
        Assert.Equal(1, nq.StackSize);
        Assert.Equal(ItemQuality.NqOnly, nq.Quality);
    }

    [Fact]
    public void CreateDefault_ClampsZeroStackToOne()
    {
        Assert.Equal(1, SellItem.CreateDefault(1, "x", false, 0).StackSize);
    }

    [Fact]
    public void ValidItem_HasNoErrorsAndNoSkipReason()
    {
        var item = Valid();
        Assert.Empty(item.Validate());
        Assert.Null(item.SkipReason());
    }

    [Fact]
    public void MissingFloor_IsNotAnErrorButIsSkipped()
    {
        var item = Valid();
        item.MinPrice = null;
        Assert.Empty(item.Validate());
        Assert.Contains("min price", item.SkipReason(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingFloor_IsNotSkippedWhereTheAutomaticMinimumApplies()
    {
        // D-122: with the automatic minimum on, the run works the floor out, so an empty one no longer blocks.
        var item = Valid();
        item.MinPrice = null;
        Assert.Null(item.SkipReason(automaticMinimum: true));
        item.Enabled = false;
        Assert.Equal("Disabled.", item.SkipReason(automaticMinimum: true));
    }

    [Fact]
    public void Disabled_IsSkipped()
    {
        var item = Valid();
        item.Enabled = false;
        Assert.Equal("Disabled.", item.SkipReason());
    }

    [Theory]
    [InlineData(nameof(SellItem.MaxListings), 0)]
    [InlineData(nameof(SellItem.Reserve), -1)]
    [InlineData(nameof(SellItem.StackSize), 0)]
    [InlineData(nameof(SellItem.Priority), -1)]
    public void OutOfRangeNumbers_AreErrors(string property, int value)
    {
        var item = Valid();
        typeof(SellItem).GetProperty(property)!.SetValue(item, value);
        Assert.NotEmpty(item.Validate());
        Assert.StartsWith("Invalid settings", item.SkipReason());
    }

    [Fact]
    public void MaxBelowMin_IsError()
    {
        var item = Valid();
        item.MaxPrice = 50;
        Assert.Contains(item.Validate(), e => e.Contains("Max price"));
    }

    [Fact]
    public void ZeroFloor_IsError()
    {
        var item = Valid();
        item.MinPrice = 0;
        Assert.NotEmpty(item.Validate());
    }

    [Fact]
    public void InvalidUndercutOverride_IsError()
    {
        var item = Valid();
        item.UndercutOverride = new UndercutSetting { Mode = UndercutMode.Percent, Amount = 100 };
        Assert.NotEmpty(item.Validate());
    }

    [Fact]
    public void Clone_IsDeep()
    {
        var item = Valid();
        item.UndercutOverride = new UndercutSetting { Amount = 5 };
        var clone = item.Clone();
        clone.UndercutOverride!.Amount = 9;
        clone.MinPrice = 1;
        Assert.Equal(5, item.UndercutOverride.Amount);
        Assert.Equal(100u, item.MinPrice);
        Assert.Equal(item.Id, clone.Id);
    }

    [Theory]
    [InlineData(999, 99)]
    [InlineData(99, 99)]
    [InlineData(20, 20)]
    [InlineData(0, 1)]
    public void ListingStackSize_CapsOlderConfigsAtMarketMaximum(int stored, int expected)
    {
        Assert.Equal(expected, new SellItem { StackSize = stored }.ListingStackSize);
    }
}
