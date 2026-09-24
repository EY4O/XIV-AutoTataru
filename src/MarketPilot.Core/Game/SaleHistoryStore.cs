using System.Text.Json;

namespace MarketPilot.Core.Game;

/// <summary>Separate history file. A failed load disables writes so corrupt/unknown data is never overwritten.</summary>
public sealed class SaleHistoryStore
{
    private readonly string path;
    private readonly List<SaleRecord> sales = [];
    private bool canWrite = true;
    public IReadOnlyList<SaleRecord> Sales => sales;
    public string? Error { get; private set; }
    private sealed record Document(int Version, List<SaleRecord> Sales);

    public SaleHistoryStore(string path)
    {
        this.path = path;
        if (!File.Exists(path)) return;
        try
        {
            var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path));
            if (document is not { Version: 1, Sales: not null } || document.Sales.Any(s =>
                s is null || !Valid(s)))
                throw new JsonException("Invalid sale history document.");
            sales.AddRange(document.Sales);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            canWrite = false;
            Error = "History could not be loaded; original file preserved. " + ex.Message;
        }
    }

    /// <summary>
    /// Days of history to keep, from the player's setting (D-109); 0 keeps everything. <see cref="Prune"/> applies it,
    /// and window imports skip rows older than it, so a sale once removed is not read back from the retainer's list.
    /// </summary>
    public int KeepDays { get; set; }

    /// <summary>Removes sales older than <see cref="KeepDays"/> and saves; returns how many were removed.</summary>
    /// <remarks>A file that failed to load is never pruned or written, like every other change to it.</remarks>
    public int Prune(DateTimeOffset now)
    {
        if (KeepDays <= 0 || !canWrite) return 0;
        var cutoff = now.AddDays(-KeepDays);
        var removed = sales.RemoveAll(s => s.Time < cutoff);
        if (removed > 0) Save();
        return removed;
    }

    public void Add(SaleRecord sale) => Add(sale, save: true);

    public int ImportWindow(ulong character, string world, ulong retainer, string retainerName,
        IReadOnlyList<RetainerHistoryRow> rows, DateTimeOffset detectedAt)
    {
        if (rows.Count > 20) throw new ArgumentException("Too many history rows.", nameof(rows));
        var occurrences = new Dictionary<RetainerHistoryRow, int>();
        var records = rows.Select(row =>
        {
            var occurrence = occurrences.GetValueOrDefault(row);
            occurrences[row] = occurrence + 1;
            return new SaleRecord(Guid.NewGuid(), character, world, row.ItemId, row.Name, row.Hq,
                row.Quantity, row.NetTotal, detectedAt, SaleSource.Window, retainer, retainerName,
                SoldAt: row.SoldAt, Buyer: row.Buyer, WindowOccurrence: occurrence);
        }).Where(s => KeepDays <= 0 || s.Time >= detectedAt.AddDays(-KeepDays)).ToArray();
        if (records.Any(s => !Valid(s))) throw new ArgumentException("Invalid history batch.", nameof(rows));
        var added = records.Count(s => !sales.Any(old => SameWindow(old, s)));
        foreach (var sale in records) Add(sale, save: false);
        if (records.Length != 0) Save();
        return added;
    }

    private void Add(SaleRecord sale, bool save)
    {
        if (!Valid(sale))
            throw new ArgumentException("Invalid sale.", nameof(sale));
        if (sales.Any(s => s.Id == sale.Id || s.NoticeId == sale.Id)) return;
        // History is saved before the listing baseline. A crash between those writes must not replay a sale.
        if (sale.Source == SaleSource.Inferred && sales.Any(s => s.CharacterId == sale.CharacterId &&
            s.RetainerId == sale.RetainerId && s.InferenceFrom == sale.InferenceFrom && s.InferenceSlot == sale.InferenceSlot)) return;
        if (sale.Source == SaleSource.Window)
        {
            if (sales.Any(s => SameWindow(s, sale))) return;
            sales.Add(AbsorbLowerSources(sale));
            if (save) Save();
            return;
        }
        var window = sales.FindIndex(s => s.Source == SaleSource.Window &&
            (sale.Source == SaleSource.Confirmed ? s.NoticeId == null : s.InferenceFrom == null) && WindowMatches(s, sale));
        if (window >= 0)
        {
            var updated = sale.Source == SaleSource.Confirmed
                ? sales[window] with { NoticeId = sale.Id, NoticeReceivedAt = sale.ReceivedAt }
                : WithInference(sales[window], sale);
            updated = AbsorbLowerSources(updated);
            sales[sales.FindIndex(s => s.Id == updated.Id)] = updated;
            if (save) Save();
            return;
        }
        // Consume one matching notice per vanished listing. Two identical stacks remain two sales.
        var index = sales.FindIndex(s => sale.Source == SaleSource.Inferred
            ? s.Source == SaleSource.Confirmed && s.DetectedAt == null && Matches(sale, s)
            : s.Source == SaleSource.Inferred && Matches(s, sale));
        if (index < 0) sales.Add(sale);
        else
        {
            var inferred = sale.Source == SaleSource.Inferred ? sale : sales[index];
            var confirmed = sale.Source == SaleSource.Confirmed ? sale : sales[index];
            sales[index] = confirmed with { RetainerId = inferred.RetainerId, Retainer = inferred.Retainer,
                InferenceFrom = inferred.InferenceFrom, DetectedAt = inferred.DetectedAt,
                ListedUnitPrice = inferred.ListedUnitPrice, InferenceSlot = inferred.InferenceSlot };
        }
        if (save) Save();
    }

    private static bool Valid(SaleRecord sale) => sale.Quantity > 0 && sale.NetTotal >= 0 && sale.ItemId != 0 &&
        sale.CharacterId != 0 && Enum.IsDefined(sale.Source) &&
        (sale.Source != SaleSource.Window || (sale.RetainerId is > 0 && !string.IsNullOrWhiteSpace(sale.Retainer) &&
            sale.SoldAt != null && !string.IsNullOrWhiteSpace(sale.Buyer) && sale.WindowOccurrence is >= 0 and < 20)) &&
        (sale.Source != SaleSource.Inferred ||
            (sale.RetainerId is > 0 && sale.InferenceSlot is < 20 && sale.InferenceFrom is { } from && sale.DetectedAt is { } to && from < to));

    private static SaleRecord WithInference(SaleRecord window, SaleRecord lower) => window with
    {
        InferenceFrom = lower.InferenceFrom, DetectedAt = lower.DetectedAt,
        InferenceSlot = lower.InferenceSlot, ListedUnitPrice = lower.ListedUnitPrice,
    };

    private SaleRecord AbsorbLowerSources(SaleRecord window)
    {
        if (window.InferenceFrom == null)
        {
            var index = sales.FindIndex(s => s.Source == SaleSource.Inferred && WindowMatches(window, s));
            if (index >= 0) { window = WithInference(window, sales[index]); sales.RemoveAt(index); }
        }
        if (window.NoticeId == null)
        {
            var index = sales.FindIndex(s => s.Source == SaleSource.Confirmed && WindowMatches(window, s));
            if (index >= 0)
            {
                var notice = sales[index];
                if (window.InferenceFrom == null) window = WithInference(window, notice);
                window = window with { NoticeId = notice.Id, NoticeReceivedAt = notice.ReceivedAt };
                sales.RemoveAt(index);
            }
        }
        return window;
    }

    private static bool SameSale(SaleRecord a, SaleRecord b) => a.CharacterId == b.CharacterId && a.World == b.World &&
        a.ItemId == b.ItemId && a.Hq == b.Hq && a.Quantity == b.Quantity && a.NetTotal == b.NetTotal;

    private static bool SameWindow(SaleRecord a, SaleRecord b) => a.Source == SaleSource.Window && SameSale(a, b) &&
        a.RetainerId == b.RetainerId && a.SoldAt == b.SoldAt && a.Buyer == b.Buyer && a.WindowOccurrence == b.WindowOccurrence;

    private static bool WindowMatches(SaleRecord window, SaleRecord lower) => SameSale(window, lower) &&
        (lower.RetainerId == null || lower.RetainerId == window.RetainerId) &&
        (window.InferenceFrom == null || lower.InferenceFrom == null ||
            (window.InferenceFrom == lower.InferenceFrom && window.InferenceSlot == lower.InferenceSlot)) &&
        (lower.InferenceFrom is { } from && lower.DetectedAt is { } to
            ? window.SoldAt > from && window.SoldAt <= to
            : lower.Source == SaleSource.Confirmed &&
              ((lower.ReceivedAt >= window.SoldAt?.AddSeconds(-1) && lower.ReceivedAt <= window.SoldAt?.AddSeconds(30)) ||
               (window.InferenceFrom != null && Matches(window, lower))));

    // Notices have no verified retainer identity. Match exact item/quality/quantity/net proceeds within the
    // observation interval, allowing 30 seconds for event delivery after detection. Attribution stays inferred.
    private static bool Matches(SaleRecord inferred, SaleRecord notice) =>
        inferred.CharacterId == notice.CharacterId && inferred.World == notice.World && inferred.ItemId == notice.ItemId &&
        inferred.Hq == notice.Hq && inferred.Quantity == notice.Quantity && inferred.NetTotal == notice.NetTotal &&
        notice.ReceivedAt > inferred.InferenceFrom && notice.ReceivedAt <= inferred.DetectedAt?.AddSeconds(30);

    public void Save()
    {
        if (!canWrite) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Document(1, sales)));
            File.Move(path + ".tmp", path, true);
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = "History remains in memory; save failed. " + ex.Message;
        }
    }
}
