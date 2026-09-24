using System.Globalization;
using System.Text.Json;
using MarketPilot.Core.Game;
using Xunit;

namespace MarketPilot.Core.Tests;

public sealed class RetainerHistoryTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-22T12:00:00Z");
    private readonly string path = Path.Combine(Path.GetTempPath(), $"mp-window-{Guid.NewGuid():N}.json");
    private sealed record Capture(int[] Numbers, string[] Text);
    private static Capture[] Captures() => JsonSerializer.Deserialize<Capture[]>(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "retainer-history.json")))!;
    private static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("M/d h:mm tt", CultureInfo.InvariantCulture)
        .Replace("AM", "a.m.").Replace("PM", "p.m.");
    private static RetainerHistoryRow[] Decode(Capture capture)
    {
        var names = new Dictionary<uint, string>();
        for (var i = 0; i < 20; i++)
        {
            names[(uint)capture.Numbers[7 * i + 5]] = capture.Text[5 * i + 4].TrimEnd('\uE03C').TrimEnd();
            // Captured strings use Chicago time; adapt only the rendered clock for other test hosts.
            capture.Text[5 * i + 3] = Clock(DateTimeOffset.FromUnixTimeSeconds(capture.Numbers[7 * i + 4]));
        }
        return RetainerHistoryRows.Decode(20, capture.Numbers, capture.Text, Now, id => names.GetValueOrDefault(id));
    }

    [Fact]
    public void BothCapturedArraysDecodeAllFortyRowsAndReplayWithoutDuplicates()
    {
        var captures = Captures();
        var rows = captures.Select(Decode).ToArray();
        Assert.All(rows, r => Assert.Equal(20, r.Length));
        Assert.Equal(49240u, rows[0][0].ItemId);
        Assert.Equal(33, rows[0][0].Quantity);
        Assert.Equal(99944, rows[0][0].NetTotal);
        Assert.Equal(DateTimeOffset.Parse("2026-09-22T02:04:23Z"), rows[0][0].SoldAt);
        Assert.Equal(1, rows[0][4].Quantity);
        Assert.True(rows[0][9].Hq);
        Assert.Equal(4, rows[1][13].Quantity);
        Assert.Equal(7064u, rows[1][7].ItemId);
        Assert.Equal(1, rows[1][7].Quantity);
        Assert.Equal(99, rows[1][19].Quantity);
        var store = new SaleHistoryStore(path);
        for (var r = 0; r < 2; r++) Assert.Equal(20, store.ImportWindow(7, "Gilgamesh", (ulong)r + 1, "Retainer", rows[r], Now));
        store = new(path);
        for (var r = 0; r < 2; r++) Assert.Equal(0, store.ImportWindow(7, "Gilgamesh", (ulong)r + 1, "Retainer", rows[r], Now.AddHours(1)));
        Assert.Equal(40, store.Sales.Count);
        Assert.All(store.Sales, s => Assert.Equal(s.SoldAt, s.Time));
    }

    [Theory]
    [InlineData("WIN")]
    [InlineData("WNI")]
    [InlineData("IWN")]
    [InlineData("INW")]
    [InlineData("NWI")]
    [InlineData("NIW")]
    public void WindowWinsEveryOrderIncludingDelayedNoticeAndReload(string order)
    {
        var row = new RetainerHistoryRow(42, "Example", false, 3, 288, Now.AddMinutes(-40), "Buyer");
        var notice = new SaleRecord(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddMinutes(-20));
        var inferred = new SaleRecord(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now,
            SaleSource.Inferred, 1, "Retainer", Now.AddHours(-1), Now, 101, 0);
        var store = new SaleHistoryStore(path);
        foreach (var source in order)
        {
            if (source == 'W') store.ImportWindow(7, "Gilgamesh", 1, "Retainer", [row], Now);
            else store.Add(source == 'I' ? inferred : notice);
            store = new(path);
        }
        var sale = Assert.Single(store.Sales);
        Assert.Equal(SaleSource.Window, sale.Source);
        Assert.Equal(row.SoldAt, sale.Time);
        Assert.Equal(row.Buyer, sale.Buyer);
        Assert.Equal(notice.Id, sale.NoticeId);
        Assert.Equal(inferred.InferenceSlot, sale.InferenceSlot);
        store.Add(notice);
        store.Add(inferred with { Id = Guid.NewGuid() });
        store.ImportWindow(7, "Gilgamesh", 1, "Retainer", [row], Now.AddHours(1));
        Assert.Single(store.Sales);
    }

    [Fact]
    public void IdenticalSameSecondSalesRemainDistinctAndConsumeOneNoticeEach()
    {
        var row = new RetainerHistoryRow(42, "Example", false, 3, 288, Now, "Buyer");
        var store = new SaleHistoryStore(path);
        store.ImportWindow(7, "Gilgamesh", 1, "Retainer", [row, row], Now);
        for (var i = 0; i < 3; i++) store.Add(new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddSeconds(1)));
        store = new(path);
        store.ImportWindow(7, "Gilgamesh", 1, "Retainer", [row, row], Now.AddMinutes(1));
        Assert.Equal(3, store.Sales.Count);
        Assert.Equal(2, store.Sales.Count(s => s.Source == SaleSource.Window && s.NoticeId != null));
        Assert.Single(store.Sales, s => s.Source == SaleSource.Confirmed);
    }

    [Fact]
    public void WindowCannotConsumeTwoDifferentInferredSlotsThroughAnAnnotatedNotice()
    {
        var row = new RetainerHistoryRow(42, "Example", false, 3, 288, Now, "Buyer");
        var store = new SaleHistoryStore(path);
        store.Add(new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddSeconds(1)));
        var inferred = new SaleRecord(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddMinutes(1),
            SaleSource.Inferred, 1, "Retainer", Now.AddMinutes(-1), Now.AddMinutes(1), 101, 0);
        store.Add(inferred);
        store.Add(inferred with { Id = Guid.NewGuid(), InferenceSlot = 1 });
        store.ImportWindow(7, "Gilgamesh", 1, "Retainer", [row, row], Now.AddMinutes(2));
        store = new(path);
        store.Add(inferred with { Id = Guid.NewGuid() });
        store.Add(inferred with { Id = Guid.NewGuid(), InferenceSlot = 1 });
        Assert.Equal(2, store.Sales.Count);
        Assert.All(store.Sales, s => Assert.Equal(SaleSource.Window, s.Source));
        Assert.Equal(new uint?[] { 0, 1 }, store.Sales.Select(s => s.InferenceSlot).Order().ToArray());
    }

    [Fact]
    public void WrongRetainerAndOldUnrelatedNoticeCannotBeSwallowed()
    {
        var row = new RetainerHistoryRow(42, "Example", false, 3, 288, Now, "Buyer");
        var store = new SaleHistoryStore(path);
        store.ImportWindow(7, "Gilgamesh", 1, "Retainer", [row], Now);
        store.Add(new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddHours(1),
            SaleSource.Inferred, 2, "Other", Now.AddMinutes(-1), Now.AddHours(1), 101, 0));
        store.Add(new(Guid.NewGuid(), 7, "Gilgamesh", 42, "Example", false, 3, 288, Now.AddHours(-1)));
        Assert.Equal(3, store.Sales.Count);
    }

    [Fact]
    public void RejectsTruncatedAndInconsistentRowsInsteadOfPartialImport()
    {
        var capture = Captures()[0];
        var rows = Decode(capture);
        string? Name(uint id) => rows.FirstOrDefault(r => r.ItemId == id)?.Name;
        Assert.Throws<InvalidDataException>(() => RetainerHistoryRows.Decode(21, [], [], Now, Name));
        Assert.Throws<InvalidDataException>(() => RetainerHistoryRows.Decode(20, capture.Numbers, capture.Text[..99], Now, Name));
        foreach (var column in new[] { 0, 1, 2, 3, 4 })
        {
            var text = capture.Text.ToArray();
            text[column] = column == 2 ? "" : "wrong";
            Assert.Throws<InvalidDataException>(() => RetainerHistoryRows.Decode(20, capture.Numbers, text, Now, Name));
        }
        var values = capture.Numbers.ToArray(); values[3] = 1;
        Assert.Throws<InvalidDataException>(() => RetainerHistoryRows.Decode(20, values, capture.Text, Now, Name));
        Assert.Throws<InvalidDataException>(() => RetainerHistoryRows.Decode(20, capture.Numbers, capture.Text, Now.AddYears(-1), Name));
        Assert.Empty(RetainerHistoryRows.Decode(0, [], [], Now, Name));
    }

    public void Dispose() { File.Delete(path); File.Delete(path + ".tmp"); }
}
