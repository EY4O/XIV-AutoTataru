using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

public class BuyingTests
{
    private static BuyItem Item() => new() { ItemId = 42, Quantity = 5, MaxUnitPrice = 100, MaxSpend = 600 };
    private static BuyListing Listing(ulong id = 1, uint quantity = 2, uint price = 90, uint tax = 9) => new(id, 2, 42, false, quantity, price, tax, false);

    [Fact] public void Purchase_WholeStacksNeverOverbuy_AndTaxCountsTowardAllCaps()
    {
        var item = Item(); var plan = new BuyingPlan(400);
        var first = Listing(); plan.Reserve(item, first, 1000, 1);
        Assert.Equal(189ul, plan.Spent); Assert.Equal(2u, plan.Quantity(item));
        Assert.Null(plan.Choose(item, [Listing(2, 4)], 1000, 1));
        Assert.Null(plan.Choose(item, [Listing(2, 3, 90, 15)], 1000, 1));
        var second = Assert.IsType<BuyListing>(plan.Choose(item, [Listing(2)], 1000, 1));
        plan.Reserve(item, second, 1000, 1);
        Assert.Equal(378ul, plan.Spent);
    }
    [Fact] public void Purchase_UnknownOutcomeCannotReplayOrRefund()
    {
        var item = Item(); var plan = new BuyingPlan(1000); var listing = Listing();
        plan.Reserve(item, listing, 1000, 1);
        Assert.Null(plan.Choose(item, [listing], 1000, 1));
        Assert.Throws<InvalidOperationException>(() => plan.Reserve(item, listing, 1000, 1));
        Assert.Equal(189ul, plan.Spent);
    }
    [Fact] public void Purchase_RejectsWrongItemQualityMannequinCeilingFundsAndSpace()
    {
        var item = Item(); var plan = new BuyingPlan(1000); var listing = Listing();
        Assert.Null(plan.Choose(item, [listing with { Hq = true }, listing with { ItemId = 43 },
            listing with { Mannequin = true }, listing with { UnitPrice = 101 }, listing with { Quantity = 0 },
            listing with { ListingId = 0 }, listing with { RetainerId = 0 }], 1000, 1));
        Assert.Null(plan.Choose(item, [listing], 188, 1));
        Assert.Null(plan.Choose(item, [listing], 1000, 0));
        item.MaxSpend = 188; Assert.Null(plan.Choose(item, [listing], 1000, 1));
    }
    [Fact] public void Purchase_ZeroRunBudgetAndDisabledEntriesNeverBuy_ButZeroItemCapsAreUnlimited()
    {
        var item = Item(); var listing = Listing();
        Assert.Null(new BuyingPlan(0).Choose(item, [listing], 1000, 1)); // the run budget is still a hard limit
        // D-062: a zero ceiling or item budget means "no limit of its own", not "never buy".
        item.MaxUnitPrice = 0; item.MaxSpend = 0;
        Assert.NotNull(new BuyingPlan(100_000).Choose(item, [listing with { UnitPrice = 999 }], 100_000, 1));
        Assert.NotNull(new BuyingPlan(1000).Choose(item, [listing], 1000, 1));
        Assert.True(item.Unlimited);
        item.MaxUnitPrice = 100; item.MaxSpend = 600; item.Enabled = false;
        Assert.Null(new BuyingPlan(1000).Choose(item, [listing], 1000, 1));
    }

    [Fact] public void FinalStack_MayPassTheRunBudgetOnce_OnlyToCompleteTheOrder()
    {
        // D-101 (user decision): the stack that completes an order may go over the run budget, once per run.
        var item = new BuyItem { ItemId = 42, Quantity = 30, MaxUnitPrice = 300 };
        var plan = new BuyingPlan(5_000) { AllowFinalStackOverrun = true };
        plan.Reserve(item, Listing(1, 20, 200, 200), 1_000_000, 5, remaining: 30); // 4,200 spent, 800 left, 10 still wanted
        // A 5-stack (1,050) is over the 800 left and would not complete the order, so it may not pass the budget.
        Assert.Null(plan.Choose(item, [Listing(2, 5, 200, 50)], 1_000_000, 5, remaining: 10));
        var finishing = Assert.IsType<BuyListing>(plan.Choose(item, [Listing(2, 5, 200, 50), Listing(3, 10, 200, 100)],
            1_000_000, 5, remaining: 10));
        Assert.Equal(3ul, finishing.ListingId);
        plan.Reserve(item, finishing, 1_000_000, 5, remaining: 10);
        Assert.Equal(1_300ul, plan.Overrun); // 4,200 + 2,100 against 5,000
        Assert.False(plan.FinalStackAvailable);

        var second = new BuyItem { ItemId = 42, Quantity = 1, MaxUnitPrice = 300 };
        Assert.Null(plan.Choose(second, [Listing(4, 1, 100, 5)], 1_000_000, 5)); // used once already
    }

    [Fact] public void FinalStack_StillRespectsCeilingOvershootAndOtherBudgets()
    {
        var item = new BuyItem { ItemId = 42, Quantity = 10, MaxUnitPrice = 300 };
        var plan = new BuyingPlan(100) { AllowFinalStackOverrun = true };
        Assert.Null(plan.Choose(item, [Listing(1, 10, 301, 150)], 1_000_000, 5));      // over the ceiling
        Assert.Null(plan.Choose(item, [Listing(1, 20, 200, 200)], 1_000_000, 5));      // 20 would overshoot 10
        Assert.Null(plan.Choose(item, [Listing(1, 10, 200, 100)], 1_000, 5));          // more than the gil held
        item.MaxSpend = 2_000;
        Assert.Null(plan.Choose(item, [Listing(1, 10, 200, 100)], 1_000_000, 5));      // over the item budget
        Assert.Contains("none of them completes the order",
            plan.Explain(new BuyItem { ItemId = 42, Quantity = 10, MaxUnitPrice = 300 }, [Listing(1, 5, 200, 50)], 1_000_000, 5));
        Assert.Null(new BuyingPlan(100).Choose(new BuyItem { ItemId = 42, Quantity = 10, MaxUnitPrice = 300 },
            [Listing(1, 10, 200, 100)], 1_000_000, 5)); // off by default in the plan: the run budget stays hard
    }

    [Fact] public void FinalStack_NeverPassesTheRunBudgetForAnEntryWithNoLimitOfItsOwn()
    {
        // D-108 (pre-launch audit): with no ceiling or item budget, the run budget is the only guardrail. A lone troll
        // stack that finishes the order must not take every gil held.
        var unlimited = new BuyItem { ItemId = 42, Quantity = 5 };
        var plan = new BuyingPlan(100_000) { AllowFinalStackOverrun = true };
        var troll = Listing(1, 5, 50_000_000, 12_500_000);
        Assert.Null(plan.Choose(unlimited, [troll], uint.MaxValue, 5));
        Assert.Contains("ceiling or budget of its own", plan.Explain(unlimited, [troll], uint.MaxValue, 5));
        Assert.True(plan.FinalStackAvailable);

        // A ceiling or an item budget bounds the overrun, so D-101 applies as before (every Auto entry has both).
        var capped = new BuyItem { ItemId = 42, Quantity = 5, MaxUnitPrice = 30_000 };
        Assert.NotNull(plan.Choose(capped, [Listing(2, 5, 25_000, 6_250)], uint.MaxValue, 5));
        var budgeted = new BuyItem { ItemId = 42, Quantity = 5, MaxSpend = 150_000 };
        Assert.NotNull(plan.Choose(budgeted, [Listing(3, 5, 25_000, 6_250)], uint.MaxValue, 5));
        Assert.Null(plan.Choose(budgeted, [troll], uint.MaxValue, 5)); // and the budget still refuses the troll
    }

    [Fact] public void Left_IsTheRunBudgetNotYetReserved()
    {
        var plan = new BuyingPlan(1_000);
        Assert.Equal(1_000ul, plan.Left);
        plan.Reserve(Item(), Listing(), 1_000, 5); // 189 with tax
        Assert.Equal(811ul, plan.Left);
        Assert.Equal(0ul, new BuyingPlan(0).Left);
    }

    [Fact] public void Explain_CountsSetAsideListingsByReason()
    {
        // D-097: the lumped "other quality, on a mannequin or already bought" figure hid a mannequin misread.
        var item = Item(); var plan = new BuyingPlan(1_000_000);
        var bought = Listing(1, 2);
        plan.Reserve(item, bought, 1_000_000, 5);
        var reason = plan.Explain(item, [bought, Listing(2) with { Hq = true }, Listing(3) with { Mannequin = true },
            Listing(4) with { Mannequin = true }, Listing(5, 2, 500)], 1_000_000, 5);
        Assert.Contains("5 listings for this item; 1 of the other quality, 2 on a mannequin, 1 already bought this run", reason);
    }

    [Fact] public void Purchase_NeverPaysMoreThanAReachableNpc()
    {
        // The 14:35 live case: Yak Milk bought at 662 and 900 per unit while Vral sells it for 617 (D-093).
        var milk = new BuyItem { ItemId = 42, Quantity = 555, KeepInStock = true };
        var plan = new BuyingPlan(100_000);
        plan.VendorPrices[milk.Id] = (617, "Vral (The Crystarium)");
        var at662 = new BuyListing(1, 2, 42, false, 99, 662, 3_276, false);
        var at900 = new BuyListing(2, 2, 42, false, 11, 900, 495, false);
        var at587 = new BuyListing(3, 2, 42, false, 10, 587, 293, false); // 5,870 + 293 = 616.3 per unit
        var at588 = new BuyListing(4, 2, 42, false, 10, 588, 294, false); // 617.4 per unit: not cheaper
        Assert.Null(plan.Choose(milk, [at662, at900, at588], 100_000, 5, remaining: 555));
        Assert.Equal(3ul, plan.Choose(milk, [at662, at900, at587, at588], 100_000, 5, remaining: 555)!.ListingId);
        Assert.Contains("617 gil/unit Vral (The Crystarium) charges", plan.Explain(milk, [at662, at900], 100_000, 5, 555));
        // Without an NPC price the same listings are fair game (Estinien entries included, D-062).
        Assert.NotNull(new BuyingPlan(100_000).Choose(milk, [at662], 100_000, 5, remaining: 555));
    }

    [Fact] public void Purchase_StockEntriesBuyOnlyTheShortfall()
    {
        // Quantity is a stock level: with 18 of 20 held the run may take a two-stack, but not a four-stack.
        var item = new BuyItem { ItemId = 42, Quantity = 20, KeepInStock = true };
        var plan = new BuyingPlan(100_000);
        Assert.Null(plan.Choose(item, [Listing(1, 4)], 100_000, 5, remaining: 2));
        Assert.NotNull(plan.Choose(item, [Listing(1, 2)], 100_000, 5, remaining: 2));
        Assert.Null(plan.Choose(item, [Listing(1, 2)], 100_000, 5, remaining: 0));
        Assert.Contains("still wanted", plan.Explain(item, [Listing(1, 4)], 100_000, 5, 2));
    }

    [Fact] public void Purchase_OvershootIsCappedAndPennyDifferencesDoNotStrandTheOrder()
    {
        // The 18:28 run: 9 at 199 (208.89/unit incl. tax) beat 99 at 199 (208.95/unit) by six hundredths of a gil,
        // stranding 24 wanted, which the next pass then overshot by 75. D-072: whole-gil tiers, best fill, capped.
        var item = new BuyItem { ItemId = 42, Quantity = 33, MaxUnitPrice = 300, AllowOvershoot = true };
        var plan = new BuyingPlan(100_000);
        BuyListing Stack(ulong id, uint quantity) => new(id, 2, 42, false, quantity, 199, quantity * 199 / 20, false);

        // Same whole-gil tier: take the stack that fills the order, not the fractionally cheaper 9.
        var choice = plan.Choose(item, [Stack(1, 9), Stack(2, 99), Stack(3, 33)], 1_000_000, 35, remaining: 33);
        Assert.Equal(33u, choice!.Quantity);
        // 99 is more than twice the 33 still wanted, so the default allowance refuses it outright.
        Assert.Null(plan.Choose(item, [Stack(2, 99)], 1_000_000, 35, remaining: 33));
        item.MaxOvershootPercent = 300;
        Assert.Equal(99u, plan.Choose(item, [Stack(2, 99)], 1_000_000, 35, remaining: 33)!.Quantity);
        item.MaxOvershootPercent = 0;
        Assert.Null(plan.Choose(item, [Stack(2, 99)], 1_000_000, 35, remaining: 33));
        Assert.Contains("against a limit of 33", plan.Explain(item, [Stack(2, 99)], 1_000_000, 35, 33));
    }

    [Fact] public void Purchase_OvershootTakesTheLargerStackButPrefersOneThatFits()
    {
        // D-065: wanting 16 with a smallest stack of 20 is unfillable until overshoot is allowed.
        var item = new BuyItem { ItemId = 42, Quantity = 16, MaxUnitPrice = 300 };
        var plan = new BuyingPlan(100_000);
        Assert.Null(plan.Choose(item, [Listing(1, 20, 200)], 100_000, 5, remaining: 16));
        item.AllowOvershoot = true;
        Assert.Equal(20u, plan.Choose(item, [Listing(1, 20, 200)], 100_000, 5, remaining: 16)!.Quantity);
        // D-066, user's call: cheapest per unit wins, even when it overshoots and a dearer stack would fit exactly.
        Assert.Equal(20u, plan.Choose(item, [Listing(1, 20, 100), Listing(2, 16, 200)], 100_000, 5, remaining: 16)!.Quantity);
        // With overshoot off, only the fitting stack is eligible at all.
        item.AllowOvershoot = false;
        Assert.Equal(16u, plan.Choose(item, [Listing(1, 20, 100), Listing(2, 16, 200)], 100_000, 5, remaining: 16)!.Quantity);
        item.AllowOvershoot = true;
        // Budgets still bound it: the run budget refuses the oversized stack.
        Assert.Null(new BuyingPlan(3_000).Choose(item, [Listing(1, 20, 200)], 100_000, 5, remaining: 16));
    }
    [Fact] public void Purchase_ChoosesTaxInclusiveUnitCost_AndUsesWideTotals()
    {
        var item = Item(); var plan = new BuyingPlan(1000);
        Assert.Equal(2ul, plan.Choose(item, [Listing(1, 2, 90, 50), Listing(2, 2, 95, 0)], 1000, 1)!.ListingId);
        Assert.True(Listing(price: uint.MaxValue, quantity: uint.MaxValue, tax: uint.MaxValue).Total > uint.MaxValue);
    }
    [Fact] public void Purchase_RunBudgetIsSharedAcrossItemsAndWorlds()
    {
        var item = Item(); var other = Item(); other.ItemId = 43;
        var plan = new BuyingPlan(300);
        plan.Reserve(item, Listing(), 1000, 1);
        Assert.Null(plan.Choose(other, [Listing(2) with { ItemId = 43 }], 1000, 1));
    }

    [Fact]
    public void BuyItemSkipReasonNamesEveryConfigBlocker()
    {
        var item = new BuyItem { ItemId = 42, Name = "Example", Quantity = 1, MaxUnitPrice = 100, MaxSpend = 100 };
        Assert.Null(item.SkipReason());
        Assert.Contains("Disabled", new BuyItem { Enabled = false }.SkipReason());
        item.Quantity = 0;
        Assert.Contains("Quantity", item.SkipReason());
        item.Quantity = 10_000;
        Assert.Contains("Quantity", item.SkipReason());
        item.Quantity = 1;
        // Zero caps are allowed now (D-062); the UI warns instead, and the run budget still applies.
        item.MaxUnitPrice = 0; item.MaxSpend = 0;
        Assert.Null(item.SkipReason());
        Assert.True(item.Unlimited);
        item.KeepInStock = true; item.Quantity = 0;
        Assert.Contains("Stock level", item.SkipReason());
    }

    [Fact]
    public void ExplainNamesTheBindingConstraint()
    {
        var item = new BuyItem { ItemId = 42, Name = "Example", Quantity = 300, MaxUnitPrice = 150, MaxSpend = 50_000 };
        var plan = new BuyingPlan(100_000);
        BuyListing Listing(ulong id, uint quantity, uint price, bool hq = false, bool mannequin = false) =>
            new(id, 7, 42, hq, quantity, price, 0, mannequin);

        Assert.Contains("0 listings for this item", plan.Explain(item, [], 1_000_000, 35));
        Assert.Contains("of the other quality", plan.Explain(item, [Listing(1, 10, 100, hq: true)], 1_000_000, 35));
        // The 15:34 live case: every ask above the ceiling.
        var pricey = plan.Explain(item, [Listing(1, 20, 199), Listing(2, 40, 250)], 1_000_000, 35);
        Assert.Contains("cheapest 199 gil/unit, smallest stack 20", pricey);
        Assert.Contains("none at or under the 150 gil/unit ceiling", pricey);
        Assert.Contains("whole stacks only", plan.Explain(item, [Listing(1, 400, 100)], 1_000_000, 35));
        var tight = new BuyItem { ItemId = 42, Name = "Example", Quantity = 300, MaxUnitPrice = 150, MaxSpend = 30_000 };
        Assert.Contains("over this item's 30,000 budget", plan.Explain(tight, [Listing(1, 300, 140)], 1_000_000, 35));
        Assert.Contains("more than you hold", plan.Explain(item, [Listing(1, 100, 140)], 1_000, 35));
        Assert.Contains("no free bag slots", plan.Explain(item, [Listing(1, 100, 140)], 1_000_000, 0));
    }
}
