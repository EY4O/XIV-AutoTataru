using System.Text.Json;
using MarketPilot.Core.Game;
using Xunit;

namespace MarketPilot.Core.Tests;

public class SaleInferenceTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-22T12:00:00Z");
    private readonly string path = Path.Combine(Path.GetTempPath(), $"mp-sales-{Guid.NewGuid():N}.json");
    private static RetainerListing Listing(uint slot = 0, uint item = 42, int qty = 3, ulong price = 101, bool hq = false) =>
        new(item, "Example", hq, qty, price, 1, "N'akin", slot, Now, Now);
    private static RetainerRecord Previous(params RetainerListing[] listings) =>
        new(7, 1, "N'akin", 0, true, 1000, listings.Length, Now, listings, Now, 1000, 1);
    private static RetainerSnapshot Current(params RetainerListing[] listings) =>
        new(7, 1, "N'akin", "Gilgamesh", Now.AddHours(1), listings);
    private static MarketTaxSnapshot Taxes(uint rate = 5) => new("Gilgamesh", Now.AddHours(-1), Now.AddDays(1), new() { [1] = rate });
    private static SaleRecord Inferred() => Assert.Single(SaleInference.Compare(Previous(Listing()), Current(), 1288, 1, Taxes()).Sales);

    [Fact]
    public void CoversAll_UsesWholeStackTaxAndDetectionTime()
    {
        var result = SaleInference.Compare(Previous(Listing(), Listing(1, 43, 1, 19, true)), Current(), 1400, 1, Taxes());
        Assert.Null(result.Unreconciled);
        Assert.Equal([288L, 19L], result.Sales.Select(s => s.NetTotal));
        Assert.All(result.Sales, s =>
        {
            Assert.Equal(SaleSource.Inferred, s.Source);
            Assert.Equal(Now.AddHours(1), s.ReceivedAt);
            Assert.Equal(Now, s.InferenceFrom);
            Assert.Equal("N'akin", s.Retainer);
        });
    }

    [Theory]
    [InlineData(0, 303)]
    [InlineData(3, 294)]
    [InlineData(5, 288)]
    public void UsesReceivedRateIncludingZero(uint rate, long net)
    {
        Assert.Equal(net, Assert.Single(SaleInference.Compare(Previous(Listing()), Current(), (uint)(1000 + net), 1, Taxes(rate)).Sales).NetTotal);
    }

    [Theory]
    [InlineData(1000, false)] // taken back
    [InlineData(1100, true)]  // partial proceeds
    [InlineData(500, true)]   // withdrawal
    public void NoPartialGuessWhenGilDoesNotCoverAll(uint gil, bool logged)
    {
        var result = SaleInference.Compare(Previous(Listing()), Current(), gil, 1, Taxes());
        Assert.Empty(result.Sales);
        Assert.Equal(logged, result.Unreconciled != null);
    }

    [Fact]
    public void SlotMovesAndOneRepriceDoNotBecomeSales()
    {
        var old = Previous(Listing(), Listing(1), Listing(2, 43));
        var result = SaleInference.Compare(old, Current(Listing(8), Listing(9, price: 99)), 1288, 1, Taxes());
        Assert.Equal(43u, Assert.Single(result.Sales).ItemId);
    }

    [Fact]
    public void IdenticalStacksUseMultiplicityAndQuality()
    {
        var result = SaleInference.Compare(Previous(Listing(), Listing(1), Listing(2, hq: true)),
            Current(Listing(7)), 1576, 1, Taxes());
        Assert.Equal(2, result.Sales.Length);
        Assert.Single(result.Sales, s => s.Hq);
        Assert.Single(result.Sales, s => !s.Hq);
    }

    [Fact]
    public void ChangedQuantityAndOurExcludedSlotAreNotSales()
    {
        var old = Previous(Listing(), Listing(1, 43)) with { InferenceExcludedSlots = [1] };
        Assert.Empty(SaleInference.Compare(old, Current(Listing(qty: 1)), 2000, 1, Taxes()).Sales);
    }

    [Fact]
    public void RepriceWithSeveralMissingStacksCannotPickAnArbitrarySalePrice()
    {
        var result = SaleInference.Compare(Previous(Listing(price: 200), Listing(1, price: 100)),
            Current(Listing(price: 150)), 1570, 1, Taxes());
        Assert.Empty(result.Sales);
        Assert.NotNull(result.Unreconciled);
    }

    [Fact]
    public void OldFilesAndFirstCaptureOnlySeedBaseline()
    {
        Assert.Empty(SaleInference.Compare(null, Current(), 1288, 1, Taxes()).Sales);
        Assert.Empty(SaleInference.Compare(Previous(Listing()) with { ListingsGil = null }, Current(), 1288, 1, Taxes()).Sales);
    }

    [Fact]
    public void IdentityAndTimeMustMatch()
    {
        foreach (var current in new[] { Current() with { RetainerId = 2 }, Current() with { CharacterId = 8 }, Current() with { CapturedAt = Now } })
            Assert.Empty(SaleInference.Compare(Previous(Listing()), current, 1288, 1, Taxes()).Sales);
    }

    [Fact]
    public void UnknownExpiredOrLateTaxesNeverGuess()
    {
        foreach (var tax in new MarketTaxSnapshot?[] { null, Taxes() with { World = "Other" }, Taxes() with { Rates = [] },
                     Taxes() with { ValidUntil = Now.AddMinutes(30) }, Taxes() with { ReceivedAt = Now.AddMinutes(1) }, Taxes(101) })
        {
            var result = SaleInference.Compare(Previous(Listing()), Current(), 2000, 1, tax);
            Assert.Empty(result.Sales);
            Assert.NotNull(result.Unreconciled);
        }
        Assert.NotNull(SaleInference.Compare(Previous(Listing()), Current(), 2000, 2, Taxes()).Unreconciled);
    }

    [Fact]
    public void InvalidSavedMoneyDoesNotOverflow()
    {
        Assert.NotNull(SaleInference.Compare(Previous(Listing(price: ulong.MaxValue)), Current(), uint.MaxValue, 1, Taxes()).Unreconciled);
    }

    [Fact]
    public void RosterRefreshCannotEraseSavedGilBaselineAcrossReload()
    {
        var store = new RetainerStore(path, () => Now);
        store.UpdateTaxes(Taxes());
        store.UpdateRoster(7, [(1, "N'akin", true, 1000, 1)]);
        store.UpdateListings(Current(Listing()) with { CapturedAt = Now }, 1000, 1);
        store.Save();
        store = new RetainerStore(path, () => Now.AddHours(1));
        store.UpdateRoster(7, [(1, "N'akin", true, 1288, 0)]);
        Assert.Single(store.UpdateListings(Current(), 1288, 1).Sales);
        Assert.Empty(store.UpdateListings(Current() with { CapturedAt = Now.AddHours(2) }, 1288, 1).Sales);
    }

    [Fact]
    public void OwnMutationExclusionSurvivesReloadAndEndsAtNextCapture()
    {
        var store = new RetainerStore(path, () => Now);
        store.UpdateTaxes(Taxes());
        store.UpdateListings(Current(Listing()) with { CapturedAt = Now }, 1000, 1);
        store.ExcludeFromInference(7, 1, 0);
        store = new RetainerStore(path, () => Now.AddHours(1));
        Assert.Empty(store.UpdateListings(Current(Listing(price: 99)), 1000, 1).Sales);
        Assert.Single(store.UpdateListings(Current() with { CapturedAt = Now.AddHours(2) }, 1283, 1).Sales);
    }

    [Fact]
    public void ReceivingSameTaxesAgainKeepsCoverage()
    {
        var store = new RetainerStore(path);
        store.UpdateTaxes(Taxes());
        store.UpdateTaxes(Taxes() with { ReceivedAt = Now.AddMinutes(1) });
        Assert.Equal(Taxes().ReceivedAt, store.Taxes!.ReceivedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfirmedWinsInEitherArrivalOrderAndRetainsReceiptTime(bool noticeFirst)
    {
        var inferred = Inferred();
        var notice = new SaleRecord(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288,
            noticeFirst ? Now.AddMinutes(20) : inferred.ReceivedAt.AddSeconds(2));
        var store = new SaleHistoryStore(path);
        store.Add(noticeFirst ? notice : inferred);
        store.Add(noticeFirst ? inferred : notice);
        var sale = Assert.Single(new SaleHistoryStore(path).Sales);
        Assert.Equal(SaleSource.Confirmed, sale.Source);
        Assert.Equal(notice.Id, sale.Id);
        Assert.Equal(notice.ReceivedAt, sale.ReceivedAt);
        Assert.Equal(inferred.Retainer, sale.Retainer);
    }

    [Fact]
    public void IdenticalNoticesConsumeOnlyOneInferenceEach()
    {
        var inferred = Inferred();
        var notice = new SaleRecord(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddMinutes(20));
        var store = new SaleHistoryStore(path);
        store.Add(notice);
        store.Add(inferred);
        store.Add(inferred with { Id = Guid.NewGuid(), RetainerId = 2, Retainer = "Pipi-o-the-brook" });
        Assert.Equal(2, store.Sales.Count);
        Assert.Single(store.Sales, s => s.Source == SaleSource.Inferred);
        store = new SaleHistoryStore(path);
        store.Add(notice with { Id = Guid.NewGuid() });
        Assert.Equal(2, store.Sales.Count);
        Assert.All(store.Sales, s => Assert.Equal(SaleSource.Confirmed, s.Source));
    }

    [Fact]
    public void CrashBeforeBaselineSaveDoesNotReplayAlreadyConfirmedInference()
    {
        var inferred = Inferred();
        var store = new SaleHistoryStore(path);
        store.Add(inferred);
        store.Add(new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddMinutes(20)));
        store = new SaleHistoryStore(path);
        store.Add(inferred with { Id = Guid.NewGuid(), DetectedAt = Now.AddHours(2), ReceivedAt = Now.AddHours(2) });
        Assert.Equal(SaleSource.Confirmed, Assert.Single(store.Sales).Source);
    }

    [Fact]
    public void DifferentNoticeIdentityOrTimeIsNotDeduplicated()
    {
        var inferred = Inferred();
        var notice = new SaleRecord(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddMinutes(20));
        var variants = new[] { notice with { CharacterId = 8 }, notice with { World = "Other" }, notice with { ItemId = 43 },
            notice with { Hq = true }, notice with { Quantity = 2 }, notice with { NetTotal = 287 },
            notice with { ReceivedAt = Now.AddSeconds(-1) }, notice with { ReceivedAt = Now.AddHours(2) } };
        var store = new SaleHistoryStore(path);
        store.Add(inferred);
        foreach (var variant in variants) store.Add(variant with { Id = Guid.NewGuid() });
        Assert.Equal(variants.Length + 1, store.Sales.Count);
    }

    [Fact]
    public void LegacyHistoryLoadsAsConfirmedAndGroupedAmountsStayWeighted()
    {
        File.WriteAllText(path, JsonSerializer.Serialize(new { Version = 1, Sales = new[] {
            new { Id = Guid.NewGuid(), CharacterId = 7ul, World = "Gilgamesh", ItemId = 42u, Name = "Example",
                Hq = false, Quantity = 1, NetTotal = 100L, ReceivedAt = Now } } }));
        var store = new SaleHistoryStore(path);
        Assert.Equal(SaleSource.Confirmed, Assert.Single(store.Sales).Source);
        store.Add(Inferred());
        var summary = Assert.Single(SaleSummary.From(store.Sales));
        Assert.Equal(4, summary.Quantity);
        Assert.Equal(97, summary.AverageNetPrice);
        Assert.Equal(388, summary.NetTotal);
    }

    public void Dispose()
    {
        File.Delete(path);
        File.Delete(path + ".tmp");
    }
}
