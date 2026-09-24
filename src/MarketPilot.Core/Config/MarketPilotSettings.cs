namespace MarketPilot.Core.Config;

public sealed class CharacterProfile
{
    public string Name { get; set; } = string.Empty;
    public List<SellItem> SellList { get; set; } = [];
}

/// <summary>Root of all persisted settings. Contains no Dalamud types.</summary>
public sealed class MarketPilotSettings
{
    public int ActionIntervalMilliseconds { get; set; } = 2000;
    public SellingSettings Selling { get; set; } = new();
    public BuyingSettings Buying { get; set; } = new();

    /// <summary>Items shared by every character.</summary>
    public List<SellItem> GlobalSellList { get; set; } = [];

    /// <summary>Per-character lists keyed by content ID.</summary>
    public Dictionary<ulong, CharacterProfile> Characters { get; set; } = [];

    public CharacterProfile GetOrCreateCharacter(ulong contentId, string name)
    {
        if (!Characters.TryGetValue(contentId, out var profile))
        {
            profile = new CharacterProfile();
            Characters[contentId] = profile;
        }
        if (!string.IsNullOrEmpty(name)) profile.Name = name;
        return profile;
    }

    /// <summary>
    /// The list a character actually sells from: global entries, with any character entry for the
    /// same (ItemId, Quality) replacing the global one. Ordered by priority, then name.
    /// </summary>
    public IReadOnlyList<SellItem> EffectiveSellList(ulong contentId)
    {
        var characterItems = Characters.TryGetValue(contentId, out var p) ? p.SellList : [];
        return GlobalSellList
            .Where(g => !characterItems.Any(c => c.SameKey(g)))
            .Concat(characterItems)
            .OrderBy(i => i.Priority)
            .ThenBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Adds an item unless the list already has the same (ItemId, Quality). Returns the entry in the list.</summary>
    public static SellItem AddOrGetExisting(List<SellItem> list, SellItem item, out bool added)
    {
        var existing = list.FirstOrDefault(i => i.SameKey(item));
        if (existing != null)
        {
            added = false;
            return existing;
        }
        list.Add(item);
        added = true;
        return item;
    }
}
