using MarketPilot.Core.Config;
using MarketPilot.Core.Import;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class TeamcraftImportTests
{
    // Teamcraft's list-details-panel writes "<title> :\n" then "<remaining>x <name>\n"; the crystals panel writes
    // "Crystals\n" then "<amount>x <name>\n" (ffxiv-teamcraft, getTextExport). Two panels pasted together, CRLF.
    private const string Paste = "Gathering :\r\n12x Iron Ore\r\n3x Cotton Boll\r\n\r\nPre crafts :\r\n4x Iron Ingot\r\n" +
                                 "Crystals\r\n9x Wind Crystal\r\n6x Fire Crystal\r\n";

    private static readonly Dictionary<string, ItemMatch> Sheet = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Iron Ore"] = new(5111, "Iron Ore", true, false),
        ["Cotton Boll"] = new(5343, "Cotton Boll", true, false),
        ["Iron Ingot"] = new(5057, "Iron Ingot", true, true),
        ["Wind Crystal"] = new(10, "Wind Crystal", true, false),
        ["Fire Crystal"] = new(8, "Fire Crystal", true, false),
        ["Allagan Tomestone of Poetics"] = new(28, "Allagan Tomestone of Poetics", false, false),
    };

    private static ItemMatch? Find(string name) => Sheet.GetValueOrDefault(name);

    [Fact] public void Parse_ReadsPanelsAndCrystals_WithTheirSections()
    {
        var parsed = TeamcraftText.Parse(Paste);
        Assert.Empty(parsed.Rejected);
        Assert.Equal(["Iron Ore", "Cotton Boll", "Iron Ingot", "Wind Crystal", "Fire Crystal"], parsed.Lines.Select(l => l.Name));
        Assert.Equal([12, 3, 4, 9, 6], parsed.Lines.Select(l => l.Quantity));
        Assert.Equal(["Gathering", "Gathering", "Pre crafts", "Crystals", "Crystals"], parsed.Lines.Select(l => l.Section));
    }

    [Fact] public void Parse_AddsRepeatsTogether_AndRejectsWhatItCannotRead()
    {
        // A line followed by an item line reads as a panel title; one that is not, and a 0x line, are rejected.
        var parsed = TeamcraftText.Parse("Gathering :\n5x Iron Ore\n0x Iron Ore\nsome note\n\nOther :\n2x iron ore\n");
        var ore = Assert.Single(parsed.Lines);
        Assert.Equal(7, ore.Quantity);
        Assert.Equal(2, parsed.Rejected.Count);
    }

    [Fact] public void Resolve_MarksRawCraftableUnmarketableUnknownAndOversized()
    {
        var rows = BuyImport.Resolve(TeamcraftText.Parse(
            "12x Iron Ore\n4x Iron Ingot\n1x Allagan Tomestone of Poetics\n2x Made Up Thing\n10000x Cotton Boll"), Find);
        Assert.Equal([ImportStatus.Ready, ImportStatus.Craftable, ImportStatus.NotMarketable, ImportStatus.Unknown,
            ImportStatus.TooMany], rows.Select(r => r.Status));
        Assert.Equal([true, false, false, false, false], rows.Select(r => r.DefaultPick));
        Assert.Equal([true, true, false, false, false], rows.Select(r => r.Importable));
    }

    [Fact] public void Import_NewGroupArrivesOnWithAutomaticLimits()
    {
        // D-094 (user decision): imports arrive on in Auto, ready for the next run and bounded by the run budget.
        // Before M13 they arrived off with no limits (D-088).
        var settings = new BuyingSettings();
        var rows = BuyImport.Resolve(TeamcraftText.Parse(Paste), Find).Where(r => r.DefaultPick).ToList();
        var plan = BuyImport.Plan(settings, null, rows);
        Assert.All(plan, c => Assert.Equal(ChangeKind.Add, c.Kind));
        var outcome = BuyImport.Apply(settings, null, " Tinctures ", keepInStock: true, plan, false, DateTimeOffset.UnixEpoch);

        Assert.Equal("Tinctures", outcome.Group.Name);
        Assert.Equal(BuyImport.Source, outcome.Group.Source);
        Assert.Equal(4, outcome.Added); // the craftable ingot was not ticked
        Assert.All(settings.Items, i =>
        {
            Assert.True(i.Enabled);
            Assert.Equal(LimitMode.Auto, i.Limits);
            Assert.True(i.KeepInStock);
            Assert.Equal(outcome.Group.Id, i.GroupId);
            Assert.False(i.Unlimited);
            Assert.False(BuyImport.NeedsLimits(settings, i));
        });
        Assert.Equal(4, BuyEntries.Merge(settings).Count); // all active, each with limits worked out at run time
    }

    [Fact] public void Reimport_UpdatesQuantities_KeepsLimits_AndRemovesOnlyWhenAsked()
    {
        var settings = new BuyingSettings();
        var first = BuyImport.Resolve(TeamcraftText.Parse("12x Iron Ore\n3x Cotton Boll\n9x Wind Crystal"), Find);
        var group = BuyImport.Apply(settings, null, "List", true, BuyImport.Plan(settings, null, first), false,
            DateTimeOffset.UnixEpoch).Group;
        var ore = settings.Items.Single(i => i.ItemId == 5111);
        ore.MaxUnitPrice = 150; ore.MaxSpend = 3000; ore.Enabled = true;

        var second = BuyImport.Resolve(TeamcraftText.Parse("20x Iron Ore\n3x Cotton Boll\n2x Fire Crystal"), Find);
        var plan = BuyImport.Plan(settings, group.Id, second);
        Assert.Equal(ChangeKind.Update, plan.Single(c => c.ItemId == 5111).Kind);
        Assert.Equal(ChangeKind.Unchanged, plan.Single(c => c.ItemId == 5343).Kind);
        Assert.Equal(ChangeKind.Add, plan.Single(c => c.ItemId == 8).Kind);
        Assert.Equal(ChangeKind.Remove, plan.Single(c => c.ItemId == 10).Kind);

        var kept = BuyImport.Apply(settings, group.Id, "ignored", false, plan, removeMissing: false, DateTimeOffset.UnixEpoch);
        Assert.Equal((1, 1, 1, 0), (kept.Added, kept.Updated, kept.Unchanged, kept.Removed));
        Assert.Equal(20, ore.Quantity);
        Assert.Equal((150u, 3000u, true), (ore.MaxUnitPrice, ore.MaxSpend, ore.Enabled));
        Assert.Contains(settings.Items, i => i.ItemId == 10);
        Assert.Single(settings.Groups);

        var removed = BuyImport.Apply(settings, group.Id, "ignored", false, BuyImport.Plan(settings, group.Id, second),
            removeMissing: true, DateTimeOffset.UnixEpoch);
        Assert.Equal(1, removed.Removed);
        Assert.DoesNotContain(settings.Items, i => i.ItemId == 10);
    }

    [Fact] public void NeedsLimits_OnlyForImportedEntriesStillOffAndUnlimited()
    {
        var imported = new BuyGroup { Source = BuyImport.Source };
        var manual = new BuyGroup();
        var settings = new BuyingSettings { Groups = [imported, manual] };
        Assert.True(BuyImport.NeedsLimits(settings, new BuyItem { GroupId = imported.Id, Enabled = false }));
        Assert.False(BuyImport.NeedsLimits(settings, new BuyItem { GroupId = imported.Id, Enabled = false, MaxUnitPrice = 1, MaxSpend = 1 }));
        Assert.False(BuyImport.NeedsLimits(settings, new BuyItem { GroupId = manual.Id, Enabled = false }));
    }

    [Fact] public void ImportedEntriesSwitchedOnWithoutLimitsStillBuyNothing()
    {
        // The 14:35 live case: an imported Yak Milk entry switched on with no ceiling or budget (D-093).
        var imported = new BuyGroup { Source = BuyImport.Source };
        var manual = new BuyGroup();
        var milk = new BuyItem { ItemId = 12888, GroupId = imported.Id, Enabled = true };
        var byHand = new BuyItem { ItemId = 5111, GroupId = manual.Id, Enabled = true };
        var settings = new BuyingSettings { Groups = [imported, manual], Items = [milk, byHand] };
        Assert.True(BuyImport.NeedsLimits(settings, milk));
        Assert.False(settings.Active(milk));
        Assert.True(settings.Active(byHand)); // hand-made entries keep the Estinien choice (D-062)
        Assert.Equal(5111u, Assert.Single(BuyEntries.Merge(settings)).Item.ItemId);

        milk.MaxUnitPrice = 700; milk.MaxSpend = 50_000;
        Assert.True(settings.Active(milk));
    }

    private static MarketSnapshot Market(params (int Price, bool Hq)[] sales) => new("Aether", DateTimeOffset.UnixEpoch,
        new MarketData { ItemID = 5111, LastUploadTime = 1,
            RecentHistory = sales.Select((s, i) => new MarketSale(s.Price, 1, s.Hq, 1000 - i)).ToArray() });

    [Fact] public void Limits_MedianPlusMargin_AndBudgetWithTax()
    {
        // A single 9,999 outlier does not move the median.
        var s = ImportLimits.Suggest(Market((100, false), (110, false), (120, false), (9999, false), (90, true)), false, 10, 20, out _);
        Assert.NotNull(s);
        Assert.Equal(138u, s.Ceiling); // median 115 * 1.2
        Assert.Equal(1449u, s.Budget); // 138 * 10 * 1.05
    }

    [Fact] public void Limits_TooFewMatchingSalesSuggestNothing()
    {
        Assert.Null(ImportLimits.Suggest(Market((100, false), (110, false), (90, true), (95, true)), false, 5, 20, out var why));
        Assert.Contains("set the limits by hand", why);
    }
}
