using System.Text.Json;
using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class AutoLimitsTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-23T12:00:00Z");

    private static MarketSnapshot Market(params (int Price, bool Hq, double DaysAgo)[] sales) => new("Aether", Now, new()
    {
        ItemID = 42, LastUploadTime = Now.ToUnixTimeMilliseconds(),
        RecentHistory = sales.Select(s => new MarketSale(s.Price, 1, s.Hq, Now.AddDays(-s.DaysAgo).ToUnixTimeSeconds())).ToArray(),
    });

    [Fact] public void Ceiling_IsTheMedianPlusMargin_AndOutliersDoNotMoveIt()
    {
        var market = Market((600, false, 1), (620, false, 1), (640, false, 2), (99_999, false, 1), (10, false, 3));
        Assert.Equal(744u, AutoLimits.Ceiling(market, false, 20, null, Now, out var why)); // median 620 +20%
        Assert.Contains("Median of 5", why);
    }

    [Fact] public void Ceiling_NeverAboveAReachableNpc()
    {
        var market = Market((700, false, 1), (720, false, 1), (740, false, 1));
        Assert.Equal(617u, AutoLimits.Ceiling(market, false, 20, 617, Now, out var why));
        Assert.Contains("capped at the NPC's 617", why);
    }

    [Fact] public void Ceiling_NeedsThreeRecentSalesOfTheSameQuality()
    {
        // Two NQ in the window, one too old, two HQ: not enough for an NQ limit.
        var market = Market((600, false, 1), (610, false, 2), (500, false, 20), (900, true, 1), (950, true, 1));
        Assert.Null(AutoLimits.Ceiling(market, false, 20, null, Now, out var why));
        Assert.Contains("fewer than 3", why);
        // An NPC price still gives a safe ceiling.
        Assert.Equal(617u, AutoLimits.Ceiling(market, false, 20, 617, Now, out _));
    }

    [Fact] public void Budget_CoversTheUnitsStillWantedWithTax()
    {
        Assert.Equal(78_120u, AutoLimits.Budget(744, 100)); // 744 × 100 × 1.05
        Assert.Equal(782u, AutoLimits.Budget(744, 0));      // at least one unit's worth
        Assert.Equal(700u, AutoLimits.Capped(744, 700));
        Assert.Equal(744u, AutoLimits.Capped(744, 0));
    }

    private static BuyListing Listing(ulong id, uint quantity, uint price) =>
        new(id, 2, 42, false, quantity, price, (uint)(quantity * price / 20), false);

    [Fact] public void Plan_AutoEntryBuysNothingWithoutALimit_ThenWithinIt()
    {
        var item = new BuyItem { ItemId = 42, Quantity = 20, Limits = LimitMode.Auto };
        var plan = new BuyingPlan(1_000_000);
        Assert.Null(plan.Choose(item, [Listing(1, 10, 100)], 1_000_000, 5));
        Assert.Contains("no automatic limit", plan.Explain(item, [Listing(1, 10, 100)], 1_000_000, 5));

        plan.AutoLimits[item.Id] = (150, AutoLimits.Budget(150, 20));
        Assert.Null(plan.Choose(item, [Listing(1, 10, 151)], 1_000_000, 5));
        Assert.Contains("150 gil/unit automatic ceiling", plan.Explain(item, [Listing(1, 10, 151)], 1_000_000, 5));
        Assert.Equal(2ul, plan.Choose(item, [Listing(1, 10, 151), Listing(2, 10, 140)], 1_000_000, 5)!.ListingId);
    }

    [Fact] public void Plan_TypedValuesCapAnAutoEntry()
    {
        var item = new BuyItem { ItemId = 42, Quantity = 20, Limits = LimitMode.Auto, MaxUnitPrice = 120, MaxSpend = 1_000 };
        var plan = new BuyingPlan(1_000_000);
        plan.AutoLimits[item.Id] = (150, 3_150);
        Assert.Equal(120u, plan.Ceiling(item));
        Assert.Equal(1_000u, plan.Budget(item));
        Assert.Null(plan.Choose(item, [Listing(1, 10, 130)], 1_000_000, 5));
        Assert.False(item.Unlimited); // Auto is never Estinien mode
    }

    [Fact] public void Plan_ManualEntriesAreUnchanged()
    {
        var item = new BuyItem { ItemId = 42, Quantity = 20, MaxUnitPrice = 0, MaxSpend = 0 };
        Assert.Equal(LimitMode.Manual, item.Limits);
        Assert.True(item.Unlimited); // D-062's explicit no-limit choice still exists
        Assert.NotNull(new BuyingPlan(1_000_000).Choose(item, [Listing(1, 10, 9_999)], 1_000_000, 5));
    }

    [Fact] public void Merge_AutoAndManualForOneItemIsAConflict_AutoWithAutoStaysAuto()
    {
        var auto = new BuyItem { ItemId = 42, Quantity = 5, Limits = LimitMode.Auto };
        var manual = new BuyItem { ItemId = 42, Quantity = 5, MaxUnitPrice = 100, MaxSpend = 1_000 };
        Assert.NotNull(Assert.Single(BuyEntries.Merge(new BuyingSettings { Items = [auto, manual] })).Conflict);

        var other = new BuyItem { ItemId = 42, Quantity = 3, Limits = LimitMode.Auto, MaxUnitPrice = 90 };
        var both = Assert.Single(BuyEntries.Merge(new BuyingSettings { Items = [auto, other] }));
        Assert.Null(both.Conflict);
        Assert.Equal(LimitMode.Auto, both.Item.Limits);
        Assert.Equal(8, both.Item.Quantity);
        Assert.Equal(90u, both.Item.MaxUnitPrice); // the typed cap carries into the combination
    }

    [Fact] public void Migration_KeepsSavedEntriesManual_ButImportsWithoutLimitsGoAuto()
    {
        // A Version 2 file: no Limits field anywhere.
        const string saved = """
            {"Groups":[{"Id":"11111111-1111-1111-1111-111111111111","Name":"Popcorn","Source":"Teamcraft"}],
             "Items":[
               {"ItemId":1,"Quantity":5,"MaxUnitPrice":0,"MaxSpend":0},
               {"ItemId":2,"Quantity":5,"MaxUnitPrice":100,"MaxSpend":1000},
               {"ItemId":3,"Quantity":5,"GroupId":"11111111-1111-1111-1111-111111111111"},
               {"ItemId":4,"Quantity":5,"GroupId":"11111111-1111-1111-1111-111111111111","MaxUnitPrice":100,"MaxSpend":1000}]}
            """;
        var settings = JsonSerializer.Deserialize<BuyingSettings>(saved)!;
        Assert.All(settings.Items, i => Assert.Equal(LimitMode.Manual, i.Limits));
        settings.MigrateToLimitModes();
        Assert.Equal([LimitMode.Manual, LimitMode.Manual, LimitMode.Auto, LimitMode.Manual], settings.Items.Select(i => i.Limits));
        Assert.True(settings.Active(settings.Items[2])); // the imported entry can buy now, with automatic limits
    }

    [Fact] public void WorldListings_CheapestStackWithinLimitsPerWorld()
    {
        // D-100, 17:37 live: 2,895 left; the smallest Cactuar Yak Milk stack within limits was 30 × 549.
        var listings = new MarketListing[]
        {
            new(549, 30, false, WorldID: 79), new(550, 99, false, WorldID: 79), new(400, 3, true, WorldID: 79),
            new(700, 1, false, WorldID: 40), // above the ceiling: listed, but nothing buyable there
            new(500, 2, false, WorldID: 73), new(600, 1, false, WorldID: 73), // 600 × 1.05 = 630 is not under the NPC's 617
        };
        var w = WorldListings.From(listings, hq: false, ceiling: 617, npcPrice: 617);
        Assert.Equal([40, 73, 79], w.Worlds.Order());
        Assert.Equal(17_294ul, w.CheapestStack[79]); // 30 × 549 × 1.05
        Assert.False(w.CheapestStack.ContainsKey(40));
        Assert.Equal(1_050ul, w.CheapestStack[73]);
        Assert.Empty(WorldListings.From(listings, false, 1, null).CheapestStack); // no automatic limit: nothing buyable
    }

    [Fact] public void Scan_AutoEntryUsesTheLimitsItIsGiven()
    {
        var item = new BuyItem { ItemId = 42, Quantity = 10, Limits = LimitMode.Auto };
        var market = new MarketSnapshot("Aether", Now, new()
        {
            ItemID = 42, LastUploadTime = Now.ToUnixTimeMilliseconds(),
            Listings = [new(100, 10, false, WorldID: 73), new(200, 10, false, WorldID: 40)],
        });
        Assert.Contains("too little", ShoppingScan.Scan(item, 10, market, 1_000_000, 73, null, "too little trade").Note);
        var scan = ShoppingScan.Scan(item, 10, market, 1_000_000, 73, (150, 2_000));
        Assert.Equal(73, Assert.Single(scan.Offers).WorldId); // the 200/unit world is over the automatic ceiling
    }
}
