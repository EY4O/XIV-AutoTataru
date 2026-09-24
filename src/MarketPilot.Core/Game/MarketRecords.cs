namespace MarketPilot.Core.Game;

public sealed record InventoryRow(uint ItemId, string Name, bool Hq, int Quantity, string Container, uint Slot);
public sealed record RetainerListing(uint ItemId, string Name, bool Hq, int Quantity, ulong UnitPrice,
    ulong RetainerId, string Retainer, uint Slot, DateTimeOffset FirstSeen, DateTimeOffset LastSeen);
/// <param name="NativeCount">
/// The game's cached listing count at capture. It does not update live after our own listing (19:09/19:16 logs),
/// so later change detection compares native count to native count, never to <paramref name="Listings"/>.
/// </param>
public sealed record RetainerSnapshot(ulong CharacterId, ulong RetainerId, string Retainer, string World,
    DateTimeOffset CapturedAt, RetainerListing[] Listings, int NativeCount = -1)
{
    /// <summary>
    /// A later native count is consistent when it equals the lagging count seen at capture or the listings actually
    /// observed (19:23: back at the retainer list the count refreshed from 0 to the 2 real listings).
    /// </summary>
    public bool Matches(int liveNativeCount) => liveNativeCount == NativeCount || liveNativeCount == Listings.Length;
}

public enum SaleSource { Confirmed, Inferred, Window }

/// <summary>Display-only history. Window records carry actual sale time; other sources retain receipt/detection time.</summary>
public sealed record SaleRecord(Guid Id, ulong CharacterId, string World, uint ItemId, string Name,
    bool Hq, int Quantity, long NetTotal, DateTimeOffset ReceivedAt,
    SaleSource Source = SaleSource.Confirmed, ulong? RetainerId = null, string? Retainer = null,
    DateTimeOffset? InferenceFrom = null, DateTimeOffset? DetectedAt = null, ulong? ListedUnitPrice = null,
    uint? InferenceSlot = null, DateTimeOffset? SoldAt = null, string? Buyer = null,
    int WindowOccurrence = 0, Guid? NoticeId = null, DateTimeOffset? NoticeReceivedAt = null)
{
    public decimal NetUnitPrice => (decimal)NetTotal / Quantity;
    public DateTimeOffset Time => SoldAt ?? ReceivedAt;
}

public sealed record SaleSummary(uint ItemId, string Name, bool Hq, long Quantity, long NetTotal, DateTimeOffset LastSeen)
{
    public decimal AverageNetPrice => (decimal)NetTotal / Quantity;
    public static SaleSummary[] From(IEnumerable<SaleRecord> sales) => sales
        .GroupBy(s => (s.ItemId, s.Hq))
        .Select(g => new SaleSummary(g.Key.ItemId, g.First().Name, g.Key.Hq,
            g.Sum(s => (long)s.Quantity), g.Sum(s => s.NetTotal), g.Max(s => s.Time))).ToArray();
}

public static class SaleNotice
{
    // Installed LogMessage macros: 745 uses lnum2=item, lnum3=quantity, lnum5=net gil;
    // 748 is the single-item variant. ILogMessage parameter indices are zero-based.
    public static SaleRecord? Decode(uint messageId, IReadOnlyList<int> parameters, ulong characterId,
        string world, DateTimeOffset receivedAt, Func<uint, string?> itemName)
    {
        if (messageId is not (745 or 748) || parameters.Count < 5 || characterId == 0) return null;
        var raw = parameters[1];
        if (raw <= 0 || raw >= 2_000_000) return null;
        var hq = raw > 1_000_000;
        var itemId = (uint)(hq ? raw - 1_000_000 : raw);
        var quantity = messageId == 748 ? 1 : parameters[2];
        var total = parameters[4];
        if (quantity <= 0 || total < 0 || itemName(itemId) is not { } name) return null;
        return new(Guid.NewGuid(), characterId, world, itemId, name, hq, quantity, total, receivedAt);
    }
}
