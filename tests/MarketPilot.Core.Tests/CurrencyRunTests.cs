using MarketPilot.Core.Shops;
using Xunit;

namespace MarketPilot.Core.Tests;

/// <summary>
/// The currency run (M20c, D-128): the plan, the exchange window, the question and the batch size. The numbers are the
/// ones the owner's recordings of 2026-11-28 showed (D-127): Yollal Extract 49228 for 20 Mathematics (item 48), row 16.
/// </summary>
public class CurrencyRunTests
{
    private const uint Mathematics = 48, Poetics = 28, Extract = 49228, Pelt = 49226;

    private static ShopEntry Entry(uint item, uint amount, uint receive = 1, bool hq = false, uint also = 0) =>
        new(1770994, 17, "Allagan Tomestones of Mathematics (Other)", item, hq, receive,
            [new ShopCost(ShopCosts.Tomestone, 2, amount)], AlsoGives: also);

    private static CurrencyRequest Request(uint item, int units, uint amount = 20, uint currency = Mathematics, string? blocked = null) =>
        new(Guid.NewGuid(), "Item " + item, item, false, units, Entry(item, amount), [new CurrencyAmount(currency, amount)],
            1049079, "Zircon", "Solution Nine", blocked);

    [Fact]
    public void ThePlanSpendsNoMoreThanIsHeld()
    {
        var plan = CurrencyRunPlanner.Plan([Request(Extract, 200)], _ => 1920);
        var stop = Assert.Single(plan.Stops);
        Assert.Equal(200, stop.Wanted);
        Assert.Equal(96, stop.Planned);
        Assert.Null(stop.Skip);
        Assert.Equal(1920u, plan.Totals[Mathematics]);
        Assert.True(plan.Buys);
    }

    [Fact]
    public void ALaterEntryGetsWhatTheEarlierOnesLeft()
    {
        var plan = CurrencyRunPlanner.Plan([Request(Extract, 3), Request(Pelt, 10)], _ => 100);
        Assert.Equal(3, plan.Stops[0].Planned);
        Assert.Equal(2, plan.Stops[1].Planned); // 40 left of 100, at 20 each
        Assert.Equal(100u, plan.Totals[Mathematics]);
    }

    [Fact]
    public void AnEntryThatCannotPayForOneExchangeIsSkippedWithAReason()
    {
        var plan = CurrencyRunPlanner.Plan([Request(Extract, 5)], _ => 19);
        Assert.Equal(0, plan.Stops[0].Planned);
        Assert.NotNull(plan.Stops[0].Skip);
        Assert.Empty(plan.Totals);
        Assert.False(plan.Buys);
    }

    [Fact]
    public void ABlockedEntryAndASatisfiedEntryPlanNothing()
    {
        var plan = CurrencyRunPlanner.Plan(
            [Request(Extract, 5, blocked: "Zircon is in another zone."), Request(Pelt, 0), Request(Extract, 1, 345, Poetics)],
            c => c == Poetics ? 400 : 2000);
        Assert.Equal("Zircon is in another zone.", plan.Stops[0].Skip);
        Assert.Equal(0, plan.Stops[1].Planned);
        Assert.Equal(1, plan.Stops[2].Planned);
        Assert.Equal(345u, plan.Totals[Poetics]);
        Assert.False(plan.Totals.ContainsKey(Mathematics));
    }

    [Fact]
    public void OnlyTheRecordedKindOfExchangeIsBought()
    {
        var one = new[] { new CurrencyAmount(Mathematics, 20) };
        Assert.Null(CurrencyRunPlanner.NotRecorded(Entry(Extract, 20), one));
        Assert.NotNull(CurrencyRunPlanner.NotRecorded(Entry(Extract, 20), [.. one, new CurrencyAmount(Poetics, 5)]));
        Assert.NotNull(CurrencyRunPlanner.NotRecorded(Entry(Extract, 20, receive: 3), one));
        Assert.NotNull(CurrencyRunPlanner.NotRecorded(Entry(Extract, 20, hq: true), one));
        Assert.NotNull(CurrencyRunPlanner.NotRecorded(Entry(Extract, 20, also: 5), one));
    }

    /// <summary>A window with the recorded layout: row 16 is Yollal Extract at 20, with 4 owned and 999 for one exchange.</summary>
    private static Dictionary<int, uint> Window(int rows = 29)
    {
        var values = new Dictionary<int, uint> { [ExchangeWindow.Count] = (uint)rows, [ExchangeWindow.CountAgain] = (uint)rows, [ExchangeWindow.Held] = 1920 };
        for (var row = 0; row < rows; row++)
        {
            values[ExchangeWindow.ItemId + row] = row == 16 ? Extract : (uint)(50000 + row);
            values[ExchangeWindow.Cost + row] = row == 16 ? 20u : 950u;
            values[ExchangeWindow.Owned + row] = row == 16 ? 4u : 0u;
            values[ExchangeWindow.Max + row] = row == 16 ? 999u : 1u;
            values[ExchangeWindow.RowNumber + row] = (uint)row;
        }
        return values;
    }

    private static Func<int, uint?> From(Dictionary<int, uint> values) => i => values.TryGetValue(i, out var v) ? v : null;

    [Fact]
    public void TheRecordedWindowReadsAndTheRowIsFoundByItemId()
    {
        var (rows, problem) = ExchangeWindow.Read(From(Window()));
        Assert.Null(problem);
        Assert.Equal(29, rows!.Count);
        var (row, why) = ExchangeWindow.Find(rows, Extract, 20);
        Assert.Null(why);
        Assert.Equal(new ExchangeRow(16, Extract, 20, 4, 999), row);
    }

    [Fact]
    public void AWindowWithAnotherLayoutIsNotRead()
    {
        var noCount = Window(); noCount.Remove(ExchangeWindow.CountAgain);
        Assert.NotNull(ExchangeWindow.Read(From(noCount)).Problem);

        var shifted = Window(); shifted[ExchangeWindow.RowNumber + 5] = 6;
        Assert.NotNull(ExchangeWindow.Read(From(shifted)).Problem);

        var missing = Window(); missing.Remove(ExchangeWindow.ItemId + 16);
        Assert.NotNull(ExchangeWindow.Read(From(missing)).Problem);

        var tooMany = Window(); tooMany[ExchangeWindow.Count] = tooMany[ExchangeWindow.CountAgain] = 123;
        Assert.NotNull(ExchangeWindow.Read(From(tooMany)).Problem);
    }

    [Fact]
    public void ARowIsRefusedWhenItIsMissingDoubledOrCostsSomethingElse()
    {
        var rows = ExchangeWindow.Read(From(Window())).Rows!;
        Assert.NotNull(ExchangeWindow.Find(rows, 12345, 20).Problem);
        Assert.NotNull(ExchangeWindow.Find(rows, Extract, 10).Problem);

        var doubled = Window(); doubled[ExchangeWindow.ItemId + 3] = Extract;
        Assert.NotNull(ExchangeWindow.Find(ExchangeWindow.Read(From(doubled)).Rows!, Extract, 20).Problem);
    }

    // The two questions the recordings showed, with the item-link bytes left out.
    private const string One = "Exchange 20 Allagan tomestones of mathematics for the following item?";
    private const string Three = "Exchange 60 Allagan tomestones of mathematics for the following item?";

    [Fact]
    public void TheRecordedQuestionsPass()
    {
        Assert.Null(ExchangeQuestion.Check(Extract, 1, One, Extract, 1, 20));
        Assert.Null(ExchangeQuestion.Check(Extract, 3, Three, Extract, 3, 60));
    }

    [Fact]
    public void AQuestionAboutAnotherItemOrCostIsRefused()
    {
        var item = ExchangeQuestion.Check(Pelt, 1, One, Extract, 1, 20);
        Assert.NotNull(item);
        Assert.False(item!.QuantityOnly);
        Assert.NotNull(ExchangeQuestion.Check(null, 1, One, Extract, 1, 20));

        var cost = ExchangeQuestion.Check(Extract, 3, "Exchange 600 tomestones for the following item?", Extract, 3, 60);
        Assert.NotNull(cost);
        Assert.False(cost!.QuantityOnly);
    }

    [Fact]
    public void AQuestionAtAnotherQuantityIsRefusedAndSaysWhenOnlyTheQuantityIsWrong()
    {
        // The quantity field did not take 3: the window still asks for one, at the cost of one.
        var stuck = ExchangeQuestion.Check(Extract, 1, One, Extract, 3, 60);
        Assert.NotNull(stuck);
        Assert.True(stuck!.QuantityOnly);

        // The quantity and the stated cost do not agree with each other either: not a plain quantity fault.
        var odd = ExchangeQuestion.Check(Extract, 2, Three, Extract, 3, 60);
        Assert.NotNull(odd);
        Assert.False(odd!.QuantityOnly);

        Assert.NotNull(ExchangeQuestion.Check(Extract, null, Three, Extract, 3, 60));
    }

    [Theory]
    [InlineData(96, 999u, 99, 1920ul, 20u, 1920L, false, 96)]  // all that is wanted
    [InlineData(200, 999u, 99, 4000ul, 20u, 4000L, false, 99)] // the quantity field allows 99
    [InlineData(5, 1u, 99, 4000ul, 950u, 4000L, false, 1)]     // the window gives one of these for an exchange
    [InlineData(50, 999u, 99, 100ul, 20u, 1920L, false, 5)]    // the approved total
    [InlineData(50, 999u, 99, 1920ul, 20u, 59L, false, 2)]     // what is held now
    [InlineData(50, 999u, 99, 1920ul, 20u, 1920L, true, 1)]    // the fallback: one at a time
    [InlineData(50, 999u, 99, 10ul, 20u, 1920L, true, 0)]      // nothing approved is left
    [InlineData(0, 999u, 99, 1920ul, 20u, 1920L, false, 0)]
    [InlineData(5, 999u, 99, 1920ul, 0u, 1920L, false, 0)]
    public void TheBatchIsTheSmallestOfEveryLimit(int left, uint windowMax, int inputMax, ulong approved, uint cost, long held,
        bool oneAtATime, int expected) =>
        Assert.Equal(expected, ExchangeBatch.Next(left, windowMax, inputMax, approved, cost, held, oneAtATime));
}
