using MarketPilot.Core.Config;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Import;

public enum ImportStatus { Ready, Craftable, NotMarketable, Unknown, TooMany }

/// <summary>A pasted line matched against the item sheet.</summary>
public sealed record ImportRow(string Name, int Quantity, string? Section, uint ItemId, ImportStatus Status)
{
    /// <summary>Only marketable items that a Buy List entry can hold may be imported.</summary>
    public bool Importable => Status is ImportStatus.Ready or ImportStatus.Craftable;

    /// <summary>Raw materials are ticked by default; craftable items only when the user asks for them (D-088).</summary>
    public bool DefaultPick => Status == ImportStatus.Ready;
}

/// <summary>What the item sheet says about a name: its id, and whether it can be bought and crafted.</summary>
public sealed record ItemMatch(uint ItemId, string Name, bool Marketable, bool Craftable);

public enum ChangeKind { Add, Update, Unchanged, Remove }

/// <summary>One line of an import preview. <see cref="Existing"/> is the group's current entry, when it has one.</summary>
public sealed record ImportChange(ChangeKind Kind, uint ItemId, string Name, int Quantity, BuyItem? Existing);

public sealed record ImportOutcome(BuyGroup Group, int Added, int Updated, int Unchanged, int Removed);

/// <summary>
/// Turns a Teamcraft paste into a Buy List group (D-088). New entries arrive switched on with automatic limits
/// (D-094), bounded by the run budget; a re-import keeps the limits, mode and on/off state already set.
/// </summary>
public static class BuyImport
{
    public const string Source = "Teamcraft";
    public const int MaxQuantity = 9999;

    public static IReadOnlyList<ImportRow> Resolve(TeamcraftText text, Func<string, ItemMatch?> find) => text.Lines
        .Select(line => find(line.Name) is not { } item
            ? new ImportRow(line.Name, line.Quantity, line.Section, 0, ImportStatus.Unknown)
            : new ImportRow(item.Name, line.Quantity, line.Section, item.ItemId,
                !item.Marketable ? ImportStatus.NotMarketable
                : line.Quantity > MaxQuantity ? ImportStatus.TooMany
                : item.Craftable ? ImportStatus.Craftable : ImportStatus.Ready))
        .ToList();

    /// <summary>
    /// The changes importing <paramref name="picked"/> would make. Into a new group everything is an Add; into an
    /// existing group, entries are matched by item (NQ, as imports are) and entries no longer in the list are Remove.
    /// </summary>
    public static IReadOnlyList<ImportChange> Plan(BuyingSettings settings, Guid? groupId, IEnumerable<ImportRow> picked)
    {
        var current = groupId is { } id
            ? settings.Items.Where(i => i.GroupId == id && !i.Hq && i.Source == BuySource.Market).GroupBy(i => i.ItemId).ToDictionary(g => g.Key, g => g.First())
            : [];
        var changes = new List<ImportChange>();
        var seen = new HashSet<uint>();
        foreach (var row in picked.Where(r => r.Importable))
        {
            if (!seen.Add(row.ItemId)) continue;
            changes.Add(current.TryGetValue(row.ItemId, out var existing)
                ? new(existing.Quantity == row.Quantity ? ChangeKind.Unchanged : ChangeKind.Update, row.ItemId, row.Name,
                    row.Quantity, existing)
                : new(ChangeKind.Add, row.ItemId, row.Name, row.Quantity, null));
        }
        changes.AddRange(current.Values.Where(e => !seen.Contains(e.ItemId))
            .Select(e => new ImportChange(ChangeKind.Remove, e.ItemId, e.Name, e.Quantity, e)));
        return changes;
    }

    /// <param name="removeMissing">Drop entries the new list no longer has; otherwise they are left as they are.</param>
    public static ImportOutcome Apply(BuyingSettings settings, Guid? groupId, string name, bool keepInStock,
        IReadOnlyList<ImportChange> changes, bool removeMissing, DateTimeOffset now)
    {
        var group = groupId is { } id ? settings.Groups.FirstOrDefault(g => g.Id == id) : null;
        if (group == null)
        {
            group = new BuyGroup { Name = name.Trim(), Source = Source };
            settings.Groups.Add(group);
        }
        group.ImportedAt = now;
        int added = 0, updated = 0, unchanged = 0, removed = 0;
        foreach (var change in changes)
        {
            switch (change.Kind)
            {
                case ChangeKind.Add:
                    settings.Items.Add(new BuyItem
                    {
                        ItemId = change.ItemId, Name = change.Name, Quantity = change.Quantity, KeepInStock = keepInStock,
                        // Ready for the next run with limits worked out for it (D-094); the run budget bounds it.
                        GroupId = group.Id, Enabled = true, Limits = LimitMode.Auto, MaxUnitPrice = 0, MaxSpend = 0,
                    });
                    added++;
                    break;
                case ChangeKind.Update:
                    change.Existing!.Quantity = change.Quantity;
                    updated++;
                    break;
                case ChangeKind.Unchanged:
                    unchanged++;
                    break;
                case ChangeKind.Remove when removeMissing:
                    settings.Items.Remove(change.Existing!);
                    removed++;
                    break;
            }
        }
        return new(group, added, updated, unchanged, removed);
    }

    /// <summary>
    /// An imported entry whose ceiling or budget is still unset. It cannot buy, switched on or not, and cannot be
    /// switched on: an imported list must never buy at any price (Estinien mode) (D-088, D-093). Entries added by hand
    /// keep the D-062 choice.
    /// </summary>
    public static bool NeedsLimits(BuyingSettings settings, BuyItem item) =>
        item.Source == BuySource.Market && item.Unlimited && settings.GroupOf(item) is { Source: Source };
}

public sealed record LimitSuggestion(uint Ceiling, uint Budget, string Reason);

/// <summary>
/// Suggested limits for an imported entry from recent data-centre sales (D-088): the median, which a few outliers
/// cannot drag, plus a margin. The budget covers the quantity at that ceiling with tax. Advisory: the user reviews
/// and switches the entry on, and the live board still decides every purchase.
/// </summary>
public static class ImportLimits
{
    public const int SampleSize = 20;
    public const decimal Tax = 0.05m;

    public static LimitSuggestion? Suggest(MarketSnapshot market, bool hq, int quantity, int marginPercent, out string reason)
    {
        var sales = (market.Data.RecentHistory ?? []).Where(s => s.Hq == hq && s.PricePerUnit > 0 && s.Quantity > 0)
            .OrderByDescending(s => s.Timestamp).Take(SampleSize).Select(s => (decimal)s.PricePerUnit).Order().ToArray();
        if (sales.Length < 3)
        {
            reason = $"Only {sales.Length} recent {(hq ? "HQ" : "NQ")} sale(s) on {market.World}; set the limits by hand.";
            return null;
        }
        var middle = sales.Length / 2;
        var median = sales.Length % 2 == 0 ? (sales[middle - 1] + sales[middle]) / 2 : sales[middle];
        var ceiling = (uint)Math.Min(decimal.Ceiling(median * (100 + Math.Clamp(marginPercent, 0, 1000)) / 100), uint.MaxValue);
        var budget = (uint)Math.Min(decimal.Ceiling(ceiling * (decimal)Math.Max(quantity, 1) * (1 + Tax)), uint.MaxValue);
        reason = $"Median of the last {sales.Length} {(hq ? "HQ" : "NQ")} sales on {market.World} is {median:N0} gil; " +
                 $"ceiling {ceiling:N0} (+{marginPercent}%), budget {budget:N0} for {quantity:N0} with tax.";
        return new(ceiling, budget, reason);
    }
}
