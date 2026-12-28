using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace MarketPilot.Game;

/// <param name="VendorSellPrice">
/// What an NPC pays for one NQ unit (Lumina Item.PriceLow; the member is verified in the installed libraries, its meaning in a
/// vendor's sell window by the M18c checklist). The automatic minimum price never goes below it (D-122).
/// </param>
/// <param name="IsGear">Can be worn, so the game may put it in the Armoury Chest (Lumina Item.EquipSlotCategory, D-130).</param>
public sealed record ItemInfo(uint Id, string Name, uint StackSize, bool CanBeHq, bool IsMarketable, uint Icon,
    uint VendorSellPrice, bool IsGear = false);

/// <summary>Read-only lookups against the game's Item sheet (Lumina via IDataManager).</summary>
public sealed class ItemCatalog(IDataManager data)
{
    private List<ItemInfo>? marketable;

    public ItemInfo? Get(uint itemId)
    {
        var row = data.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        return row is { } item ? ToInfo(item) : null;
    }

    /// <summary>Marketable items whose name contains the query, or the exact item for a numeric ID.</summary>
    public IReadOnlyList<ItemInfo> Search(string query, int max = 25)
    {
        query = query.Trim();
        if (query.Length == 0) return [];

        if (uint.TryParse(query, out var id))
            return Get(id) is { } byId ? [byId] : [];

        if (query.Length < 2) return [];

        marketable ??= data.GetExcelSheet<Item>()
            .Select(ToInfo)
            .Where(i => i.IsMarketable && i.Name.Length > 0)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return marketable
            .Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(max)
            .ToList();
    }

    private List<ItemInfo>? named;

    /// <summary>
    /// Like <see cref="Search"/>, but an item that cannot go on the market board is also returned when
    /// <paramref name="alsoWanted"/> says so: the Buy List uses it for items a currency shop gives (M20a, D-125).
    /// </summary>
    public IReadOnlyList<ItemInfo> Search(string query, Func<uint, bool> alsoWanted, int max = 25)
    {
        query = query.Trim();
        if (query.Length == 0) return [];
        if (uint.TryParse(query, out var id)) return Get(id) is { } byId ? [byId] : [];
        if (query.Length < 2) return [];
        named ??= data.GetExcelSheet<Item>().Select(ToInfo).Where(i => i.Name.Length > 0)
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return named.Where(i => i.Name.Contains(query, StringComparison.OrdinalIgnoreCase) && (i.IsMarketable || alsoWanted(i.Id)))
            .Take(max).ToList();
    }

    private Dictionary<string, ItemInfo>? byName;

    /// <summary>
    /// The item with exactly this English name, ignoring case, for Teamcraft imports (D-088). Every item is indexed, not
    /// only marketable ones, so an unsellable match can be named rather than reported unknown. Marketable names are
    /// unique in the installed data; where an unmarketable duplicate exists, the marketable row wins.
    /// </summary>
    public ItemInfo? FindExact(string name)
    {
        if (byName == null)
        {
            byName = new(StringComparer.OrdinalIgnoreCase);
            foreach (var info in data.GetExcelSheet<Item>().Select(ToInfo).Where(i => i.Name.Length > 0))
                if (!byName.TryGetValue(info.Name, out var seen) || (!seen.IsMarketable && info.IsMarketable))
                    byName[info.Name] = info;
        }
        return byName.GetValueOrDefault(name.Trim());
    }

    /// <summary>Some crafting class has a recipe for this item: the RecipeLookup row, keyed by item id, names one.</summary>
    public bool IsCraftable(uint itemId) => data.GetExcelSheet<RecipeLookup>().GetRowOrDefault(itemId) is { } r &&
        new[] { r.CRP.RowId, r.BSM.RowId, r.ARM.RowId, r.GSM.RowId, r.LTW.RowId, r.WVR.RowId, r.ALC.RowId, r.CUL.RowId }
            .Any(id => id != 0);

    // An item can be listed on the market board when it has a market search category.
    private static ItemInfo ToInfo(Item item) => new(
        item.RowId,
        item.Name.ExtractText(),
        item.StackSize,
        item.CanBeHq,
        !item.IsUntradable && item.ItemSearchCategory.RowId != 0,
        item.Icon,
        item.PriceLow,
        item.EquipSlotCategory.RowId != 0);
}
