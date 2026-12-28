namespace MarketPilot.Core.Vendors;

/// <summary>Where an NPC stands: a Level placement in the installed data, or a position seen in game (D-090, D-091).</summary>
/// <param name="HasAetheryte">The zone has a main aetheryte, so the game's own teleport can reach it.</param>
public sealed record VendorPlace(uint TerritoryId, string Zone, float X, float Y, float Z, bool HasAetheryte);

/// <summary>One NPC selling an item for gil, and where to find them.</summary>
/// <param name="Price">The item's standard vendor price (Item.PriceMid); confirmed in the shop window at stage 4.</param>
/// <param name="Learned">The position was seen in game rather than read from the Level sheet.</param>
public sealed record VendorOffer(uint ItemId, uint ShopId, uint NpcId, string NpcName, VendorPlace Place, uint Price,
    bool Learned = false);

/// <summary>A gil shop row. <see cref="QuestGated"/> rows need a quest the player may not have done.</summary>
public sealed record ShopRow(uint ShopId, uint ItemId, bool QuestGated);

/// <summary>
/// Which NPCs sell each item for gil (M12, D-090). Built from the game's shop, NPC and placement sheets, never from a
/// hand-typed list. The Level sheet places only some vendors; positions seen in game fill in the rest (D-091).
/// Read-only: it answers "who sells this, where", nothing more.
/// </summary>
public sealed class VendorIndex
{
    private readonly Dictionary<uint, List<(uint Npc, uint Shop)>> sellers;
    private readonly Dictionary<uint, VendorPlace[]> places;
    private readonly Dictionary<uint, string> names;
    private readonly Dictionary<uint, uint> prices;
    private readonly HashSet<uint> questOnly;

    private VendorIndex(Dictionary<uint, List<(uint Npc, uint Shop)>> sellers, Dictionary<uint, VendorPlace[]> places,
        Dictionary<uint, string> names, Dictionary<uint, uint> prices, HashSet<uint> questOnly)
    {
        this.sellers = sellers; this.places = places; this.names = names; this.prices = prices; this.questOnly = questOnly;
        Npcs = sellers.Values.SelectMany(s => s.Select(p => p.Npc)).ToHashSet();
    }

    public static readonly VendorIndex Empty = new([], [], [], [], []);

    /// <summary>Every NPC that sells something for gil without a quest, placed or not: the ones worth learning.</summary>
    public IReadOnlySet<uint> Npcs { get; }

    public int ItemCount => sellers.Count;

    /// <summary>What an NPC asks in gil for the item, wherever it stands; null when none sells it without a quest.</summary>
    public uint? GilPrice(uint itemId) =>
        sellers.ContainsKey(itemId) && prices.GetValueOrDefault(itemId) is > 0 and var price ? price : null;

    /// <summary>
    /// NPCs selling the item and where they stand: Level placements plus positions seen in game. Zones the game's
    /// teleport can reach come first, then the cheapest, then by zone and name.
    /// </summary>
    public IReadOnlyList<VendorOffer> For(uint itemId, IReadOnlyDictionary<uint, IReadOnlyList<VendorPlace>>? learned = null)
    {
        if (!sellers.TryGetValue(itemId, out var npcs)) return [];
        var price = prices.GetValueOrDefault(itemId);
        var offers = new List<VendorOffer>();
        foreach (var (npc, shop) in npcs)
        {
            foreach (var place in places.GetValueOrDefault(npc) ?? [])
                if (offers.All(o => o.NpcId != npc || o.Place.TerritoryId != place.TerritoryId))
                    offers.Add(new(itemId, shop, npc, names.GetValueOrDefault(npc, $"NPC {npc}"), place, price));
            if (learned?.GetValueOrDefault(npc) is not { } seen) continue;
            foreach (var place in seen)
                if (offers.All(o => o.NpcId != npc || o.Place.TerritoryId != place.TerritoryId))
                    offers.Add(new(itemId, shop, npc, names.GetValueOrDefault(npc, $"NPC {npc}"), place, price, Learned: true));
        }
        offers.Sort((a, b) => a.Place.HasAetheryte != b.Place.HasAetheryte ? (a.Place.HasAetheryte ? -1 : 1)
            : a.Price != b.Price ? a.Price.CompareTo(b.Price)
            : string.CompareOrdinal(a.Place.Zone, b.Place.Zone) is var zone and not 0 ? zone
            : string.CompareOrdinal(a.NpcName, b.NpcName));
        return offers;
    }

    /// <summary>Sold only by shops that need a quest; such offers are not listed, but the reason is kept.</summary>
    public bool QuestOnly(uint itemId) => questOnly.Contains(itemId) && !sellers.ContainsKey(itemId);

    /// <summary>Sold for gil, but by no NPC whose position is known yet, from the data or from a visit.</summary>
    public bool LocationUnknown(uint itemId, IReadOnlyDictionary<uint, IReadOnlyList<VendorPlace>>? learned = null) =>
        sellers.ContainsKey(itemId) && For(itemId, learned).Count == 0;

    /// <param name="npcShops">Every (NPC, shop) pair, after following the NPC's menus to the shops they open.</param>
    /// <param name="placements">Where each NPC stands; an NPC with several placements yields one offer per zone.</param>
    public static VendorIndex Build(IEnumerable<ShopRow> rows, IEnumerable<(uint Npc, uint Shop)> npcShops,
        IEnumerable<(uint Npc, VendorPlace Place)> placements, Func<uint, string> npcName, Func<uint, uint> price)
    {
        var sells = new Dictionary<uint, HashSet<uint>>();
        var gated = new HashSet<uint>();
        foreach (var row in rows)
        {
            if (row.ItemId == 0) continue;
            if (row.QuestGated) { gated.Add(row.ItemId); continue; }
            (sells.TryGetValue(row.ShopId, out var items) ? items : sells[row.ShopId] = []).Add(row.ItemId);
        }
        var sellers = new Dictionary<uint, List<(uint Npc, uint Shop)>>();
        var names = new Dictionary<uint, string>();
        foreach (var (npc, shop) in npcShops.Where(p => sells.ContainsKey(p.Shop)).Distinct())
        {
            if (!names.ContainsKey(npc)) names[npc] = npcName(npc);
            foreach (var item in sells[shop])
            {
                var list = sellers.TryGetValue(item, out var l) ? l : sellers[item] = [];
                if (list.All(p => p.Npc != npc)) list.Add((npc, shop));
            }
        }
        var places = placements.Where(p => names.ContainsKey(p.Npc)).GroupBy(p => p.Npc)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Place).DistinctBy(p => p.TerritoryId).ToArray());
        var prices = sellers.Keys.ToDictionary(item => item, price);
        return new(sellers, places, names, prices, gated);
    }
}
