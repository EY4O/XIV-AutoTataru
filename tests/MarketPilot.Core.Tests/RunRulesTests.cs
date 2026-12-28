using System.Net;
using System.Net.Http.Headers;
using MarketPilot.Core.Config;
using MarketPilot.Core.Game;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Tasks;
using Xunit;

namespace MarketPilot.Core.Tests;

/// <summary>The rules added after the audit of 2026-12-27 (D-130, D-131).</summary>
public class RunRulesTests
{
    private DateTimeOffset now = DateTimeOffset.UnixEpoch;
    private DateTimeOffset Now() => now;

    // ---- One approval is for one run

    [Fact]
    public void Route_IsUsableOnceAndOnlyWhileYoung()
    {
        var offer = new RouteOffer(Now);
        Assert.False(offer.Usable); Assert.NotNull(offer.Refusal);

        offer.Offer();
        Assert.True(offer.Usable); Assert.Null(offer.Refusal);

        offer.Use();
        Assert.False(offer.Usable); Assert.Contains("used", offer.Refusal);
        Assert.True(offer.Fresh); // the figures themselves are still good for the run that is using them

        offer.Offer();
        Assert.True(offer.Usable);
        now += RouteOffer.Lifetime;
        Assert.False(offer.Usable); Assert.Contains("old", offer.Refusal);

        offer.Offer(); offer.Withdraw();
        Assert.False(offer.Usable); Assert.Null(offer.ScannedAt);
    }

    [Fact]
    public void Route_IsWithdrawnWhenItsPriceLimitsChange()
    {
        var item = new BuyItem { ItemId = 42, Name = "Ore", Limits = LimitMode.Auto };
        var settings = new BuyingSettings { ImportMarginPercent = 20, Items = [item] };
        var offer = new RouteOffer(Now, () => RouteLimits.Of(settings));
        offer.Offer(RouteLimits.Of(settings));
        Assert.True(offer.Usable);

        settings.ImportMarginPercent = 18;
        Assert.False(offer.Usable); Assert.Contains("limits changed", offer.Refusal); Assert.True(offer.Fresh);
        settings.ImportMarginPercent = 20;
        Assert.True(offer.Usable); // put back: the route fits again

        item.MaxUnitPrice = 100; Assert.False(offer.Usable); item.MaxUnitPrice = 0;
        item.MaxSpend = 100; Assert.False(offer.Usable); item.MaxSpend = 0;
        item.Limits = LimitMode.Manual; Assert.False(offer.Usable); item.Limits = LimitMode.Auto;
        settings.VendorItemsOnMarket = !settings.VendorItemsOnMarket; Assert.False(offer.Usable);
        offer.Offer(RouteLimits.Of(settings)); Assert.True(offer.Usable);

        // What does not touch the route's limits leaves it alone.
        settings.Items.Add(new BuyItem { ItemId = 43, Name = "Milk", Limits = LimitMode.Auto });
        settings.MaxSpendPerRun = 5_000;
        Assert.True(offer.Usable);
    }

    [Fact]
    public void Route_WithOnlyTypedLimitsIgnoresTheMargin()
    {
        var settings = new BuyingSettings { ImportMarginPercent = 20,
            Items = [new BuyItem { ItemId = 42, Limits = LimitMode.Manual, MaxUnitPrice = 100, MaxSpend = 1_000 }] };
        var planned = RouteLimits.Of(settings);
        settings.ImportMarginPercent = 5;
        Assert.True(planned.StillHold(RouteLimits.Of(settings)));
    }

    // ---- Why a held item was not sold

    [Fact]
    public void PassedOver_NamesOneReasonPerItem_AndStaysQuietWhenAnotherOneSells()
    {
        (uint, bool, PassReason)[] held = [(1, true, PassReason.ArmouryChest), (1, true, PassReason.Worn), (2, false, PassReason.ArmouryChest),
            (3, false, PassReason.Materia), (4, true, PassReason.Wearing), (4, false, PassReason.Crest)];
        var report = PassedOver.Report(held, new HashSet<(uint, bool)> { (2, false), (3, false) });
        Assert.Equal([(1u, true, PassReason.Worn), (3u, false, PassReason.Materia), (4u, true, PassReason.Wearing), (4u, false, PassReason.Crest)], report);
    }

    [Fact]
    public void PassedOver_EveryReasonHasItsOwnWords()
    {
        var texts = Enum.GetValues<PassReason>().Select(r => PassedOver.Explain(r, true)).ToList();
        Assert.Equal(texts.Count, texts.Distinct().Count());
        Assert.All(texts, t => Assert.Contains("HQ", t));
        Assert.Contains("NQ", PassedOver.Explain(PassReason.Worn, false));
    }

    // ---- Automatic limits belong to what they were worked out from

    [Fact]
    public void SavedLimit_IsReusedOnlyForTheSameDataCentreMarginAndNpcPrice()
    {
        var book = new AutoLimitBook(Now);
        var basis = new LimitBasis("Aether", 20, 150);
        book.Record(42, false, 100, "why", basis);

        Assert.Equal(100u, book.GetFresh(42, false, new LimitBasis("Aether", 20, 150))!.Ceiling);
        Assert.Null(book.GetFresh(42, false, basis with { DataCentre = "Primal" }));
        Assert.Null(book.GetFresh(42, false, basis with { MarginPercent = 5 }));
        Assert.Null(book.GetFresh(42, false, basis with { NpcPrice = 90 }));
        Assert.Null(book.GetFresh(42, false, basis with { NpcPrice = null }));
        Assert.Null(book.GetFresh(42, true, basis));

        now += AutoLimitBook.Fresh;
        Assert.Null(book.GetFresh(42, false, basis));
        Assert.NotNull(book.Get(42, false, "Aether", 20)); // still shown, with its age
        Assert.Null(book.Get(42, false, "Primal", 20));
        Assert.Null(book.Get(42, false, "Aether", 25));
    }

    [Fact]
    public void ScanBasis_ChangesWithTheEntrysOwnLimits()
    {
        var limits = new LimitBasis("Aether", 20, null);
        var item = new BuyItem { Limits = LimitMode.Auto, MaxUnitPrice = 100 };
        var before = ScanBasis.Of(item, limits);
        Assert.Equal(before, ScanBasis.Of(item, new LimitBasis("Aether", 20, null)));
        item.MaxUnitPrice = 200; Assert.NotEqual(before, ScanBasis.Of(item, limits));
        item.MaxUnitPrice = 100; item.Limits = LimitMode.Manual; Assert.NotEqual(before, ScanBasis.Of(item, limits));
    }

    [Fact]
    public void LimitDeadline_GrowsWithTheListAndStaysBounded()
    {
        Assert.Equal(TimeSpan.FromMinutes(3), AutoLimits.FetchDeadline(0));
        Assert.Equal(TimeSpan.FromMinutes(3), AutoLimits.FetchDeadline(20));
        Assert.Equal(TimeSpan.FromSeconds(1260), AutoLimits.FetchDeadline(200)); // 200 requests at one a second no longer fit in 180
        Assert.Equal(TimeSpan.FromHours(1), AutoLimits.FetchDeadline(int.MaxValue));
        Assert.Equal(TimeSpan.FromMinutes(3), AutoLimits.FetchDeadline(-1));
    }

    // ---- What became of a purchase

    private static readonly PurchaseExpectation Two = new(2, 189, CountBefore: 5, GilBefore: 1000);
    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    [Fact]
    public void Purchase_IsBoughtOnlyOnTheExactChange()
    {
        Assert.Equal(PurchaseVerdict.Waiting, PurchaseOutcome.Judge(Two, (7, 811), Seconds(1), null));
        Assert.Equal(PurchaseVerdict.Bought, PurchaseOutcome.Judge(Two, (7, 811), Seconds(2), null));
        Assert.Equal(PurchaseVerdict.Bought, PurchaseOutcome.Judge(Two, (7, 811), Seconds(30), null)); // late, but proven
        Assert.Equal(PurchaseVerdict.Waiting, PurchaseOutcome.Judge(Two, (7, 1000), Seconds(10), null));
        Assert.Equal(PurchaseVerdict.Waiting, PurchaseOutcome.Judge(Two, (5, 811), Seconds(10), null));
        Assert.Equal(PurchaseVerdict.Waiting, PurchaseOutcome.Judge(Two, (8, 811), Seconds(10), null));
    }

    [Fact]
    public void Purchase_IsRefusedOnlyOnAnErrorWithNothingChanged()
    {
        Assert.Equal(PurchaseVerdict.Refused, PurchaseOutcome.Judge(Two, (5, 1000), Seconds(6), Seconds(5)));
        Assert.Equal(PurchaseVerdict.Waiting, PurchaseOutcome.Judge(Two, (5, 1000), Seconds(5), Seconds(4.9)));
        // No error answer: silence is never taken for a refusal.
        Assert.Equal(PurchaseVerdict.Waiting, PurchaseOutcome.Judge(Two, (5, 1000), Seconds(20), null));
        Assert.Equal(PurchaseVerdict.Unknown, PurchaseOutcome.Judge(Two, (5, 1000), Seconds(20.1), null));
        // An error, but gil or items moved: not a clean refusal, so the run halts as before.
        Assert.Equal(PurchaseVerdict.Unknown, PurchaseOutcome.Judge(Two, (5, 811), Seconds(21), Seconds(20)));
        Assert.Equal(PurchaseVerdict.Unknown, PurchaseOutcome.Judge(Two, (7, 1000), Seconds(21), Seconds(20)));
        // The exact change wins over an error answer.
        Assert.Equal(PurchaseVerdict.Bought, PurchaseOutcome.Judge(Two, (7, 811), Seconds(6), Seconds(6)));
        // A busy inventory proves nothing, and does not stop the clock.
        Assert.Equal(PurchaseVerdict.Waiting, PurchaseOutcome.Judge(Two, null, Seconds(10), Seconds(8)));
        Assert.Equal(PurchaseVerdict.Unknown, PurchaseOutcome.Judge(Two, null, Seconds(21), Seconds(19)));
    }

    [Fact]
    public void RefusedPurchase_HandsBackTheGilButNeverTheListing()
    {
        var item = new BuyItem { ItemId = 42, Quantity = 5, MaxUnitPrice = 100, MaxSpend = 600 };
        var first = new BuyListing(1, 2, 42, false, 2, 90, 9, false);
        var second = first with { ListingId = 2 };
        var plan = new BuyingPlan(400);
        plan.Reserve(item, first, 1000, 1);
        plan.Reserve(item, second, 1000, 1);
        Assert.Throws<InvalidOperationException>(() => plan.ReleaseRefused(item, first)); // only the latest one
        plan.ReleaseRefused(item, second);
        Assert.Equal(189ul, plan.Spent); Assert.Equal(2u, plan.Quantity(item));
        Assert.Throws<InvalidOperationException>(() => plan.ReleaseRefused(item, second)); // and only once
        Assert.Null(plan.Choose(item, [second], 1000, 1));
        Assert.NotNull(plan.Choose(item, [second with { ListingId = 3 }], 1000, 1));
    }

    [Fact]
    public void RefusedFinalStack_GivesTheOneOverrunBack()
    {
        var item = new BuyItem { ItemId = 42, Quantity = 10, MaxUnitPrice = 300 };
        var plan = new BuyingPlan(1_000) { AllowFinalStackOverrun = true };
        var stack = new BuyListing(1, 2, 42, false, 10, 200, 100, false);
        plan.Reserve(item, stack, 1_000_000, 5, remaining: 10);
        Assert.Equal(1_100ul, plan.Overrun);
        plan.ReleaseRefused(item, stack);
        Assert.Equal(0ul, plan.Overrun); Assert.Equal(0ul, plan.Spent); Assert.True(plan.FinalStackAvailable);
    }

    [Fact]
    public void Confirmation_RefusesAnHqItemForAnNqPurchaseOnly()
    {
        var hq = $"Purchase 1 iron ingot{PurchaseConfirmation.HqMark} for 105 gil (5 fee included)?";
        const string nq = "Purchase 1 iron ingot for 105 gil (5 fee included)?";
        Assert.NotNull(PurchaseConfirmation.QualityProblem(hq, hq: false));
        Assert.Null(PurchaseConfirmation.QualityProblem(hq, hq: true));
        Assert.Null(PurchaseConfirmation.QualityProblem(nq, hq: false));
        Assert.Null(PurchaseConfirmation.QualityProblem(nq, hq: true)); // not recorded in game yet, so it proves nothing
    }

    // ---- What a stopped run had already bought

    [Fact]
    public void Receipt_AddsUpAndWarnsOnlyWhenANewRunWouldRepeatIt()
    {
        var receipt = new RunReceipt();
        Assert.Null(receipt.AfterEarlyStop()); Assert.Equal("", receipt.Summary());
        receipt.Add("Iron Ore", false, 10, 1000, "gil", keepsStock: true);
        receipt.Add("Iron Ore", false, 6, 600, "gil", keepsStock: true);
        Assert.Equal($"16 Iron Ore for {1600:N0} gil", receipt.Summary());
        Assert.False(receipt.WouldRepeat); Assert.DoesNotContain("full quantity again", receipt.AfterEarlyStop());
        receipt.Add("Yak Milk", true, 1, 5, "gil", keepsStock: false);
        Assert.Contains("1 Yak Milk HQ", receipt.Summary());
        Assert.Contains("full quantity again", receipt.AfterEarlyStop());
        Assert.Contains("and 1 more", receipt.Summary(most: 1));
        receipt.Clear();
        Assert.True(receipt.Empty);
    }

    // ---- Settings changed during a run

    [Fact]
    public void SettingsGuard_LooksWhenAnnouncedEverySecondOrWhenForced()
    {
        var text = "a"; var revision = 0L; var described = 0;
        var guard = new SettingsGuard(() => { described++; return text; }, () => revision, Now);
        guard.Begin();
        for (var i = 0; i < 100; i++) Assert.False(guard.Changed());
        Assert.Equal(1, described); // no work on frames where nothing moved

        revision++; Assert.False(guard.Changed()); Assert.Equal(2, described); // a save that changed no setting
        text = "b"; Assert.False(guard.Changed()); // unannounced: not seen yet...
        Assert.True(guard.Changed(force: true)); // ...but never missed before spending
        text = "a"; Assert.True(guard.Changed()); // and it stays changed until the next run

        guard.Begin(); Assert.False(guard.Changed());
        text = "c"; now += SettingsGuard.Recheck; Assert.True(guard.Changed());

        guard.Begin(); text = "d"; revision++; Assert.True(guard.Changed());
    }

    // ---- Stock, hotkey, unload, logout, config file

    [Fact]
    public void ArmouryChest_CountsAsHeldStock()
    {
        var none = StockCount.Of(5111, false, 10, 0, [], new StockOptions(true, true, 48), now);
        Assert.Equal(10, none.Total); Assert.DoesNotContain(none.Sources, s => s.Label.Contains("Armoury"));
        var some = StockCount.Of(5111, false, 10, 0, [], new StockOptions(true, true, 48), now, armoury: 2);
        Assert.Equal(12, some.Total); Assert.Contains(some.Sources, s => s.Label == "Armoury Chest");
    }

    [Fact]
    public void StopHotkey_WorksWithExtraModifiersHeld()
    {
        var stop = new Hotkey { KeyCode = 123 };
        Assert.True(stop.PressedLoosely(true, false, false, false));
        Assert.True(stop.PressedLoosely(true, true, true, true));
        Assert.False(stop.Pressed(true, false, true, false)); // other hotkeys stay exact
        Assert.False(stop.PressedLoosely(false, false, false, false));
        Assert.False(new Hotkey().PressedLoosely(true, false, false, false)); // unbound

        var ctrlStop = new Hotkey { KeyCode = 123, Ctrl = true };
        Assert.False(ctrlStop.PressedLoosely(true, false, false, false)); // its own modifier is still required
        Assert.True(ctrlStop.PressedLoosely(true, true, true, false));

        var add = new Hotkey { KeyCode = 123, Ctrl = true };
        Assert.False(stop.PressedLoosely(true, true, false, false, add)); // Ctrl+F12 is the other binding's own press
        Assert.True(stop.PressedLoosely(true, false, true, false, add));
        Assert.True(add.PressedLoosely(true, true, false, false, add)); // the same combination on both still stops
    }

    [Fact]
    public void Shutdown_RunsEveryStepAndNamesTheFailures()
    {
        var ran = new List<string>(); var reported = new List<string>();
        var failed = Shutdown.Run((name, _) => { reported.Add(name); throw new InvalidOperationException("log is gone"); },
            ("a", () => ran.Add("a")), ("b", () => throw new InvalidOperationException()), ("save", () => ran.Add("save")));
        Assert.Equal(["a", "save"], ran); Assert.Equal(["b"], failed); Assert.Equal(["b"], reported);
    }

    [Fact]
    public void Logout_HaltsARunUnlessItsOwnWorldVisitCausedIt()
    {
        Assert.True(LogoutRule.Halts(runActive: true, changingWorld: false));
        Assert.False(LogoutRule.Halts(runActive: true, changingWorld: true));
        Assert.False(LogoutRule.Halts(runActive: false, changingWorld: false));
    }

    [Fact]
    public void UnreadableConfig_IsCopiedAndNeverOverwritten()
    {
        var folder = Directory.CreateTempSubdirectory("autotataru-test-");
        try
        {
            var path = Path.Combine(folder.FullName, "MarketPilot.json");
            Assert.Null(UnreadableConfig.SetAside(path, now)); // a fresh install has no file
            File.WriteAllText(path, "");
            Assert.Null(UnreadableConfig.SetAside(path, now)); // nothing in it to keep
            File.WriteAllText(path, "{\"Version\":5,\"Sett");
            var first = UnreadableConfig.SetAside(path, now)!; var second = UnreadableConfig.SetAside(path, now)!;
            Assert.NotEqual(first, second);
            Assert.Equal(File.ReadAllText(path), File.ReadAllText(first));
            Assert.Equal(File.ReadAllText(path), File.ReadAllText(second));
        }
        finally { folder.Delete(recursive: true); }
    }

    // ---- Universalis asks for a pause

    private sealed class Always(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return Task.FromResult(answer()); }
    }

    [Fact]
    public async Task LongRetryAfter_FailsAtOnceAndIsCapped()
    {
        using var handler = new Always(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromDays(3));
            return response;
        });
        using var http = new HttpClient(handler);
        var waits = new List<TimeSpan>();
        var client = new UniversalisClient(http, Now, (time, _) => { waits.Add(time); now += time; return Task.CompletedTask; });
        var token = TestContext.Current.CancellationToken;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(42, false, 20, "Aether", token));
        Assert.Contains("15 minutes", ex.Message);
        Assert.Equal(1, handler.Calls);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(43, false, 20, "Aether", token));
        Assert.Equal(1, handler.Calls); // still paused: nothing is sent
        Assert.Empty(waits);
        now += UniversalisClient.MaxPause; // three days became fifteen minutes
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(43, false, 20, "Aether", token));
        Assert.Equal(2, handler.Calls);
    }
}
