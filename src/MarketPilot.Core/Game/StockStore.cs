using System.Text.Json;

namespace MarketPilot.Core.Game;

public sealed record StockItem(uint ItemId, bool Hq, long Quantity);

/// <summary>
/// What one container group held when last seen (D-089): the saddlebag (<see cref="OwnerId"/> 0) or one retainer's
/// inventory pages and crystals. Market listings are not stock; they are for sale.
/// </summary>
public sealed record StockSnapshot(ulong CharacterId, string Kind, ulong OwnerId, string Name, DateTimeOffset At, StockItem[] Items)
{
    public const string Saddlebag = "Saddlebag";
    public const string Retainer = "Retainer";
}

/// <summary>Last seen saddlebag and retainer stock per character, in stock.json, saved like the retainer roster.</summary>
public sealed class StockStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>A reading identical to the saved one only refreshes its time on disk this often.</summary>
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(10);

    private readonly string path;
    private readonly Func<DateTimeOffset> clock;
    private readonly List<StockSnapshot> snapshots = [];
    private bool canWrite = true;
    private sealed record Document(int Version, List<StockSnapshot> Snapshots);

    public string? Error { get; private set; }
    public bool Dirty { get; private set; }

    public StockStore(string path, Func<DateTimeOffset>? clock = null)
    {
        this.path = path; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (!File.Exists(path)) return;
        try
        {
            var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(path));
            if (document is not { Version: 1, Snapshots: not null } || document.Snapshots.Any(s =>
                s is null || s.CharacterId == 0 || s.Items is null || s.Kind is not (StockSnapshot.Saddlebag or StockSnapshot.Retainer)))
                throw new JsonException("Invalid stock document.");
            var cutoff = this.clock() - Retention;
            snapshots.AddRange(document.Snapshots.Where(s => s.At >= cutoff));
            foreach (var s in snapshots) written[Key(s)] = s.At;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            canWrite = false;
            Error = "Saved stock could not be loaded; original file preserved. " + ex.Message;
        }
    }

    public IReadOnlyList<StockSnapshot> For(ulong characterId) => snapshots.Where(s => s.CharacterId == characterId).ToList();

    /// <summary>
    /// Replaces the previous reading of the same saddlebag or retainer. The reading's time always moves in memory; an
    /// unchanged reading is only marked for saving every <see cref="RefreshEvery"/>, since the saddlebag is read every
    /// second while it is open.
    /// </summary>
    public void Record(StockSnapshot snapshot)
    {
        var key = Key(snapshot);
        var index = snapshots.FindIndex(s => Key(s) == key);
        var changed = index < 0 || snapshots[index].Name != snapshot.Name || !Same(snapshots[index].Items, snapshot.Items);
        if (index < 0) snapshots.Add(snapshot); else snapshots[index] = snapshot;
        if (changed || !written.TryGetValue(key, out var at) || snapshot.At - at >= RefreshEvery) Dirty = true;
    }

    private readonly Dictionary<(ulong, string, ulong), DateTimeOffset> written = [];
    private static (ulong, string, ulong) Key(StockSnapshot s) => (s.CharacterId, s.Kind, s.OwnerId);

    private static bool Same(StockItem[] a, StockItem[] b) =>
        a.Length == b.Length && a.OrderBy(i => i.ItemId).ThenBy(i => i.Hq).SequenceEqual(b.OrderBy(i => i.ItemId).ThenBy(i => i.Hq));

    public void Save()
    {
        if (!canWrite) { Dirty = false; return; }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Document(1, snapshots)));
            File.Move(path + ".tmp", path, true);
            foreach (var s in snapshots) written[Key(s)] = s.At;
            Error = null; Dirty = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = "Stock remains in memory; save failed. " + ex.Message;
        }
    }
}

/// <param name="Excluded">Why this source is shown but not counted, or null when it counts.</param>
public sealed record StockSource(string Label, long Quantity, DateTimeOffset? At, string? Excluded);

public sealed record StockBreakdown(IReadOnlyList<StockSource> Sources)
{
    public long Total => Sources.Where(s => s.Excluded == null).Sum(s => s.Quantity);
}

public sealed record StockOptions(bool CountSaddlebag, bool CountRetainers, int RetainerMaxAgeHours);

/// <summary>
/// How many of an item the character holds across bags, Armoury Chest, crystals, saddlebag and retainers (D-089, D-130).
/// The first three are live; equipped gear is in use and never counts. The saddlebag and retainers are the last readings, so retainer stock older than the configured age is
/// shown but not counted: ventures and withdrawals made while the plugin was not watching would make it wrong.
/// </summary>
public static class StockCount
{
    public static StockBreakdown Of(uint itemId, bool hq, long bags, long crystals, IEnumerable<StockSnapshot> stored,
        StockOptions options, DateTimeOffset now, long armoury = 0)
    {
        var sources = new List<StockSource> { new("Bags", bags, null, null) };
        if (armoury > 0) sources.Add(new("Armoury Chest", armoury, null, null));
        if (crystals > 0) sources.Add(new("Crystals", crystals, null, null));
        sources.AddRange(Stored(itemId, hq, stored, options, now));
        return new(sources);
    }

    /// <summary>
    /// The saddlebag and retainer part only. A buy run takes this once, at start, as a fixed baseline and adds live bag
    /// counts to it, so nothing stale is re-read while it runs.
    /// </summary>
    public static IReadOnlyList<StockSource> Stored(uint itemId, bool hq, IEnumerable<StockSnapshot> stored,
        StockOptions options, DateTimeOffset now)
    {
        var sources = new List<StockSource>();
        foreach (var snapshot in stored.OrderBy(s => s.Kind == StockSnapshot.Saddlebag ? 0 : 1).ThenBy(s => s.Name))
        {
            var quantity = snapshot.Items.Where(i => i.ItemId == itemId && i.Hq == hq).Sum(i => i.Quantity);
            if (quantity <= 0) continue;
            var retainer = snapshot.Kind == StockSnapshot.Retainer;
            var excluded = retainer
                ? !options.CountRetainers ? "retainer stock is not counted (Settings > Buying)"
                  : now - snapshot.At > TimeSpan.FromHours(Math.Max(1, options.RetainerMaxAgeHours))
                      ? $"older than {Math.Max(1, options.RetainerMaxAgeHours)} h; visit the retainer to refresh"
                      : null
                : !options.CountSaddlebag ? "saddlebag is not counted (Settings > Buying)" : null;
            sources.Add(new(retainer ? snapshot.Name : "Saddlebag", quantity, snapshot.At, excluded));
        }
        return sources;
    }

    /// <summary>The counted saddlebag and retainer units, for a run's fixed baseline.</summary>
    public static long StoredTotal(uint itemId, bool hq, IEnumerable<StockSnapshot> stored, StockOptions options,
        DateTimeOffset now) => Stored(itemId, hq, stored, options, now).Where(s => s.Excluded == null).Sum(s => s.Quantity);
}
