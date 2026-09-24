using System.Text.Json;

namespace MarketPilot.Core.Game;

/// <summary>
/// One retainer as last seen. Display only (D-042): selling never reads this; it keeps using session snapshots
/// matched against live counts. <see cref="NativeCount"/> is the game's own (possibly lagging) listing count.
/// </summary>
public sealed record RetainerRecord(ulong CharacterId, ulong RetainerId, string Name, int Order, bool Available, uint Gil,
    int NativeCount, DateTimeOffset RosterSeenAt, RetainerListing[] Listings, DateTimeOffset? ListingsObservedAt,
    uint? ListingsGil = null, byte? ListingTown = null, uint[]? InferenceExcludedSlots = null);

/// <summary>Last in-game comparison of one item/quality: the lowest competing (non-own) ask, if any. Display only.</summary>
public sealed record MarketQuoteSummary(uint ItemId, bool Hq, int? LowestCompetitor, DateTimeOffset CapturedAt);

/// <summary>Per-character retainer roster and last observed listings, persisted like the sale history.</summary>
public sealed class RetainerStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    private readonly string path;
    private readonly Func<DateTimeOffset> clock;
    private readonly List<RetainerRecord> records = [];
    private readonly List<MarketQuoteSummary> quotes = [];
    private bool canWrite = true;
    // Quotes were added later; older files without them still load (optional parameter).
    private sealed record Document(int Version, List<RetainerRecord> Retainers, List<MarketQuoteSummary>? Quotes = null,
        MarketTaxSnapshot? Taxes = null);

    public MarketTaxSnapshot? Taxes { get; private set; }

    public string? Error { get; private set; }
    public bool Dirty { get; private set; }

    public RetainerStore(string path, Func<DateTimeOffset>? clock = null)
    {
        this.path = path; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (!File.Exists(path)) return;
        try
        {
            var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path));
            if (document is not { Version: 1, Retainers: not null } || document.Retainers.Any(r =>
                r is null || r.CharacterId == 0 || r.RetainerId == 0 || string.IsNullOrWhiteSpace(r.Name) || r.Listings is null))
                throw new JsonException("Invalid retainer document.");
            var cutoff = this.clock() - Retention;
            records.AddRange(document.Retainers.Where(r => (r.ListingsObservedAt ?? r.RosterSeenAt) >= cutoff || r.RosterSeenAt >= cutoff));
            quotes.AddRange((document.Quotes ?? []).Where(q => q is { ItemId: > 0 } && q.CapturedAt >= cutoff));
            Taxes = document.Taxes is { Rates: not null } tax ? tax : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            canWrite = false;
            Error = "Saved retainers could not be loaded; original file preserved. " + ex.Message;
        }
    }

    public IReadOnlyList<RetainerRecord> For(ulong characterId) =>
        records.Where(r => r.CharacterId == characterId).OrderBy(r => r.Order).ToList();

    /// <summary>The game's roster is authoritative for names, order, availability, gil and native count.</summary>
    public void UpdateRoster(ulong characterId, IReadOnlyList<(ulong Id, string Name, bool Available, uint Gil, int NativeCount)> roster)
    {
        if (characterId == 0 || roster.Count == 0) return;
        var now = clock();
        for (var order = 0; order < roster.Count; order++)
        {
            var (id, name, available, gil, count) = roster[order];
            var index = records.FindIndex(r => r.CharacterId == characterId && r.RetainerId == id);
            var old = index < 0 ? null : records[index];
            var updated = old == null
                ? new RetainerRecord(characterId, id, name, order, available, gil, count, now, [], null)
                : old with { Name = name, Order = order, Available = available, Gil = gil, NativeCount = count, RosterSeenAt = now };
            if (old == null || old.Name != name || old.Order != order || old.Available != available || old.Gil != gil ||
                old.NativeCount != count) Dirty = true;
            if (index < 0) records.Add(updated); else records[index] = updated;
        }
        // Retainers no longer on the character's roster are gone (dismissed); drop them.
        var ids = roster.Select(r => r.Id).ToHashSet();
        if (records.RemoveAll(r => r.CharacterId == characterId && !ids.Contains(r.RetainerId)) > 0) Dirty = true;
    }

    /// <summary>Records a captured snapshot. Listing content changes and observation time both mark the store dirty.</summary>
    public SaleInferenceResult UpdateListings(RetainerSnapshot snapshot, uint? gil = null, byte? town = null)
    {
        if (snapshot.CharacterId == 0 || snapshot.RetainerId == 0) return new([]);
        var index = records.FindIndex(r => r.CharacterId == snapshot.CharacterId && r.RetainerId == snapshot.RetainerId);
        var previous = index < 0 ? null : records[index];
        var result = gil is { } g && town is { } t ? SaleInference.Compare(previous, snapshot, g, t, Taxes) : new([]);
        if (index < 0)
        {
            var order = records.Where(r => r.CharacterId == snapshot.CharacterId).Select(r => r.Order + 1).DefaultIfEmpty(0).Max();
            records.Add(new(snapshot.CharacterId, snapshot.RetainerId, snapshot.Retainer, order, true, 0, snapshot.NativeCount,
                snapshot.CapturedAt, snapshot.Listings, snapshot.CapturedAt, gil, town));
        }
        else records[index] = records[index] with { Listings = snapshot.Listings, ListingsObservedAt = snapshot.CapturedAt,
            ListingsGil = gil, ListingTown = town, InferenceExcludedSlots = null };
        Dirty = true;
        return result;
    }

    /// <summary>Exclude an old slot before our price action can change it, including an uncertain action/reload.</summary>
    public void ExcludeFromInference(ulong character, ulong retainer, uint slot)
    {
        var index = records.FindIndex(r => r.CharacterId == character && r.RetainerId == retainer);
        if (index < 0) return;
        var old = records[index];
        records[index] = old with { InferenceExcludedSlots = (old.InferenceExcludedSlots ?? []).Append(slot).Distinct().ToArray() };
        Dirty = true;
        Save();
    }

    public void UpdateTaxes(MarketTaxSnapshot taxes)
    {
        if (taxes.ValidUntil <= taxes.ReceivedAt || taxes.Rates.Count == 0 || taxes.Rates.Values.Any(r => r > 100)) return;
        // Reopening the same rate period does not invalidate existing snapshot coverage.
        if (Taxes is { } old && old.World == taxes.World && old.ValidUntil == taxes.ValidUntil &&
            old.Rates.Count == taxes.Rates.Count && old.Rates.All(p => taxes.Rates.GetValueOrDefault(p.Key, uint.MaxValue) == p.Value)) return;
        Taxes = taxes;
        Dirty = true;
    }

    public MarketQuoteSummary? Quote(uint itemId, bool hq) => quotes.FirstOrDefault(q => q.ItemId == itemId && q.Hq == hq);

    /// <summary>Keeps only the newest comparison per item/quality.</summary>
    public void UpdateQuote(MarketQuoteSummary quote)
    {
        if (quote.ItemId == 0) return;
        var index = quotes.FindIndex(q => q.ItemId == quote.ItemId && q.Hq == quote.Hq);
        if (index >= 0 && quotes[index].CapturedAt >= quote.CapturedAt) return;
        if (index < 0) quotes.Add(quote); else quotes[index] = quote;
        Dirty = true;
    }

    public void Save()
    {
        if (!canWrite) { Dirty = false; return; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Document(1, records, quotes, Taxes)));
            File.Move(path + ".tmp", path, true);
            Error = null; Dirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = "Retainers remain in memory; save failed. " + ex.Message;
        }
    }
}

/// <summary>Filtering and totals for the Retainers tab (pure, unit-tested).</summary>
public static class RetainerView
{
    public sealed record Row(RetainerRecord Record, bool MatchedItem);
    public sealed record Totals(int Available, int Total, int Selling, ulong Gil)
    {
        public int Slots => Available * 20;
    }

    public enum Standing { Lowest, AtFloor, Over, Unknown }

    /// <summary>Where one listing stands against the cheapest competitor. Sorts Lowest, At floor, Over (by amount), Unknown.</summary>
    public sealed record Badge(Standing Standing, ulong Over) : IComparable
    {
        public int CompareTo(object? other) => other is not Badge b ? 1 :
            Standing != b.Standing ? Standing.CompareTo(b.Standing) : Over.CompareTo(b.Over);
        public override string ToString() => Standing switch
        {
            Standing.Lowest => "Lowest", Standing.AtFloor => $"At floor (+{Over:N0})",
            Standing.Over => $"+{Over:N0} over", _ => "Unknown",
        };
    }

    /// <summary>
    /// Lowest: no competitor at or below our price. At floor: a competitor is cheaper but our price is at our minimum, so
    /// selling cannot follow. Over: a competitor is cheaper by <see cref="Badge.Over"/>. Unknown: no comparison yet.
    /// </summary>
    public static Badge Evaluate(ulong ourPrice, bool compared, int? lowestCompetitor, uint? minPrice)
    {
        if (!compared) return new(Standing.Unknown, 0);
        if (lowestCompetitor is not { } lowest || ourPrice <= (ulong)lowest) return new(Standing.Lowest, 0);
        var over = ourPrice - (ulong)lowest;
        return minPrice is { } min && ourPrice <= min ? new(Standing.AtFloor, over) : new(Standing.Over, over);
    }

    /// <summary>
    /// Keeps retainers whose name or any listed item matches <paramref name="filter"/>. An item match is flagged so the
    /// UI can expand that retainer. Unavailable retainers are included only when <paramref name="showUnavailable"/>.
    /// </summary>
    public static IReadOnlyList<Row> Filter(IEnumerable<RetainerRecord> records, string filter, bool showUnavailable)
    {
        var rows = new List<Row>();
        foreach (var record in records)
        {
            if (!record.Available && !showUnavailable) continue;
            if (filter.Length == 0) { rows.Add(new(record, false)); continue; }
            var item = record.Listings.Any(l => l.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || l.ItemId.ToString() == filter);
            if (item || record.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) rows.Add(new(record, item));
        }
        return rows;
    }

    /// <summary>Only available retainers count toward selling and gil; inactive ones cannot sell.</summary>
    public static Totals Summarize(IReadOnlyCollection<RetainerRecord> records) => new(
        records.Count(r => r.Available), records.Count,
        records.Where(r => r.Available).Sum(r => r.Listings.Length),
        (ulong)records.Where(r => r.Available).Sum(r => (long)r.Gil));
}
