using MarketPilot.Core.Config;
using Xunit;

namespace MarketPilot.Core.Tests;

public class SettingsTests
{
    [Fact]
    public void Defaults_MatchUserChoices()
    {
        var s = new SellingSettings();
        Assert.Equal(UndercutMode.Flat, s.DefaultUndercut.Mode);
        Assert.Equal(1m, s.DefaultUndercut.Amount);
        Assert.False(s.AddHoveredItemHotkey.IsBound);
        Assert.False(s.EmergencyStopHotkey.IsBound);
        Assert.False(s.SellingEnabled);
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void AutomaticMinimum_IsOnByDefault_AndForSettingsSavedBeforeIt()
    {
        // D-122 (user decision): on for every install, so a file saved before the setting existed loads with it on.
        Assert.True(new SellingSettings().AutomaticMinPrice);
        var old = System.Text.Json.JsonSerializer.Deserialize<SellingSettings>("""{"SellingEnabled":true,"MinFreeSlots":2}""")!;
        Assert.True(old.SellingEnabled);
        Assert.True(old.AutomaticMinPrice);
        var off = System.Text.Json.JsonSerializer.Deserialize<SellingSettings>("""{"AutomaticMinPrice":false}""")!;
        Assert.False(off.AutomaticMinPrice);
    }

    [Fact]
    public void GlobalDefaultAsDefaultStrategy_IsError()
    {
        var s = new SellingSettings { DefaultStrategy = PricingStrategy.GlobalDefault };
        Assert.NotEmpty(s.Validate());
    }

    [Fact]
    public void EffectiveList_CharacterOverridesGlobalForSameItemAndQuality()
    {
        var settings = new MarketPilotSettings();
        settings.GlobalSellList.Add(new SellItem { ItemId = 1, ItemName = "A", Priority = 5 });
        settings.GlobalSellList.Add(new SellItem { ItemId = 2, ItemName = "B", Priority = 1 });
        settings.GlobalSellList.Add(new SellItem { ItemId = 1, ItemName = "A", Quality = ItemQuality.HqOnly, Priority = 7 });

        var ch = settings.GetOrCreateCharacter(42, "Tester");
        ch.SellList.Add(new SellItem { ItemId = 1, ItemName = "A", Priority = 0, MinPrice = 999 });

        var list = settings.EffectiveSellList(42);

        Assert.Equal(3, list.Count);
        Assert.Equal(999u, list[0].MinPrice);          // character override, priority 0
        Assert.Equal(2u, list[1].ItemId);              // global B, priority 1
        Assert.Equal(ItemQuality.HqOnly, list[2].Quality); // global HQ A is a different key, kept
    }

    [Fact]
    public void EffectiveList_UnknownCharacter_IsGlobalOnly()
    {
        var settings = new MarketPilotSettings();
        settings.GlobalSellList.Add(new SellItem { ItemId = 1 });
        Assert.Single(settings.EffectiveSellList(123));
    }

    [Fact]
    public void GetOrCreateCharacter_UpdatesNameAndReusesProfile()
    {
        var settings = new MarketPilotSettings();
        var a = settings.GetOrCreateCharacter(7, "Old");
        var b = settings.GetOrCreateCharacter(7, "New");
        Assert.Same(a, b);
        Assert.Equal("New", b.Name);
    }

    [Fact]
    public void AddOrGetExisting_RejectsDuplicateKey()
    {
        var list = new List<SellItem>();
        var first = MarketPilotSettings.AddOrGetExisting(list, new SellItem { ItemId = 1 }, out var added1);
        var second = MarketPilotSettings.AddOrGetExisting(list, new SellItem { ItemId = 1 }, out var added2);
        MarketPilotSettings.AddOrGetExisting(list, new SellItem { ItemId = 1, Quality = ItemQuality.HqOnly }, out var added3);

        Assert.True(added1);
        Assert.False(added2);
        Assert.True(added3);
        Assert.Same(first, second);
        Assert.Equal(2, list.Count);
    }

    [Theory]
    [InlineData(UndercutMode.Flat, 1, "1 gil")]
    [InlineData(UndercutMode.Percent, 2.5, "2.5%")]
    public void Undercut_ToString(UndercutMode mode, double amount, string expected)
    {
        Assert.Equal(expected, new UndercutSetting { Mode = mode, Amount = (decimal)amount }.ToString());
    }

    [Fact]
    public void NegativeUndercut_IsError()
    {
        Assert.NotEmpty(new UndercutSetting { Amount = -1 }.Validate());
    }

    [Theory]
    [InlineData(60, 60)]
    [InlineData(0, 30)]
    [InlineData(10, 30)]
    [InlineData(120, 120)]
    public void SnapshotMaxAge_NeverBelowThirtyMinutes(int reuse, int expected)
    {
        Assert.Equal(TimeSpan.FromMinutes(expected), new SellingSettings { SnapshotReuseMinutes = reuse }.SnapshotMaxAge);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(121)]
    public void SnapshotReuse_OutOfRange_IsError(int reuse)
    {
        Assert.NotEmpty(new SellingSettings { SnapshotReuseMinutes = reuse }.Validate());
    }

    [Fact]
    public void AutoRetainerModes_AreExclusiveAndRetainerModeNeedsSnapshotReuse()
    {
        Assert.Empty(new SellingSettings { DuringAutoRetainerRetainers = true }.Validate());
        Assert.NotEmpty(new SellingSettings { DuringAutoRetainerRetainers = true, AfterAutoRetainer = true }.Validate());
        Assert.NotEmpty(new SellingSettings { DuringAutoRetainerRetainers = true, SnapshotReuseMinutes = 0 }.Validate());
    }
}
