using MarketPilot.Core.Vendors;

namespace MarketPilot.Core.Shops;

/// <summary>
/// One cost of a currency-shop row, as the game's SpecialShop sheet holds it (M20, D-125). What <see cref="CostId"/>
/// means depends on <see cref="CostType"/>; <see cref="ShopCosts.Resolve"/> turns it into a real item.
/// </summary>
/// <param name="Collectability">A minimum collectability for the item handed over; no installed row uses it.</param>
public sealed record ShopCost(byte CostType, uint CostId, uint Amount, ushort Collectability = 0);

/// <summary>An amount of a currency, where the currency is a real item id (a tomestone, a scrip, a seal, a token).</summary>
public sealed record CurrencyAmount(uint ItemId, uint Amount);

/// <summary>
/// One thing a currency shop gives for one exchange: a row of a SpecialShop, seen from one of the items it hands out.
/// </summary>
/// <param name="Index">The row's position in the shop. A game patch may move rows; see <see cref="CurrencyShopIndex.Find"/>.</param>
/// <param name="ReceiveCount">Units of <paramref name="ItemId"/> one exchange gives.</param>
/// <param name="QuestId">A quest the row or its shop needs, or 0.</param>
/// <param name="AchievementId">An achievement the row needs, or 0.</param>
/// <param name="AlsoGives">A second item the same exchange hands out, or 0.</param>
public sealed record ShopEntry(uint ShopId, int Index, string ShopName, uint ItemId, bool Hq, uint ReceiveCount,
    IReadOnlyList<ShopCost> Costs, uint QuestId = 0, uint AchievementId = 0, uint AlsoGives = 0);

/// <summary>An NPC that opens a currency shop, and where it stands: from the Level sheet, or seen in game (D-091).</summary>
public sealed record ShopNpc(uint NpcId, string Name, IReadOnlyList<VendorPlace> Places, bool Learned);

public static class ShopCosts
{
    /// <summary>
    /// Cost types read from the installed game data on 2026-11-28 (D-125). 0: the id is the item itself (seals, tokens,
    /// MGP). 2: the id is a Tomestones row, and TomestonesItem names the item. 3: the id is a scrip index that no sheet
    /// resolves; the game does, at run time. 1 occurs on 88 costs and is not understood.
    /// </summary>
    public const byte Item = 0, Tomestone = 2, Scrip = 3;

    /// <summary>
    /// Turns a row's costs into real currency items, or says why it cannot. A row is never half resolved: one cost that
    /// cannot be named makes the whole row unsupported, so nothing can be approved against a guessed currency.
    /// </summary>
    /// <param name="tomestoneItems">Tomestones row id to tomestone item id, from the TomestonesItem sheet.</param>
    /// <param name="scripItem">Scrip index to item id, or 0 when it cannot be worked out. Supplied by the game layer.</param>
    public static (IReadOnlyList<CurrencyAmount>? Costs, string? Unsupported) Resolve(ShopEntry entry,
        IReadOnlyDictionary<uint, uint> tomestoneItems, Func<uint, uint> scripItem)
    {
        if (entry.Costs.Count == 0) return (null, "The game data gives this exchange no cost.");
        var totals = new List<CurrencyAmount>();
        foreach (var cost in entry.Costs)
        {
            if (cost.Collectability > 0)
                return (null, "This exchange needs a collectable of a minimum rating, which is not supported.");
            uint item;
            switch (cost.CostType)
            {
                case Item: item = cost.CostId; break;
                case Tomestone:
                    if (!tomestoneItems.TryGetValue(cost.CostId, out item))
                        return (null, $"Tomestone index {cost.CostId} is not in the game data.");
                    break;
                case Scrip:
                    item = scripItem(cost.CostId);
                    if (item == 0) return (null, $"The scrip for index {cost.CostId} could not be worked out.");
                    break;
                default: return (null, $"Cost type {cost.CostType} is not understood yet.");
            }
            if (item == 0 || cost.Amount == 0) return (null, "The game data gives this exchange an empty cost.");
            // The same currency twice in one row adds up, so a total is never understated.
            var at = totals.FindIndex(t => t.ItemId == item);
            if (at >= 0) totals[at] = new(item, checked(totals[at].Amount + cost.Amount)); else totals.Add(new(item, cost.Amount));
        }
        return (totals, null);
    }
}

/// <summary>
/// Which currency shops give each item, and which NPCs open them (M20, D-125). Built from the game's sheets, never from
/// a hand-typed list. Read-only: it answers "what does this cost, in what, from whom", nothing more. Shops that no NPC
/// opens (test and event rows) are left out.
/// </summary>
public sealed class CurrencyShopIndex
{
    private readonly Dictionary<uint, List<ShopEntry>> byItem;
    private readonly Dictionary<uint, List<ShopEntry>> byShop;
    private readonly Dictionary<uint, List<uint>> shopNpcs;
    private readonly Dictionary<uint, VendorPlace[]> places;
    private readonly Dictionary<uint, string> names;

    private CurrencyShopIndex(Dictionary<uint, List<ShopEntry>> byItem, Dictionary<uint, List<ShopEntry>> byShop,
        Dictionary<uint, List<uint>> shopNpcs, Dictionary<uint, VendorPlace[]> places, Dictionary<uint, string> names)
    {
        this.byItem = byItem; this.byShop = byShop; this.shopNpcs = shopNpcs; this.places = places; this.names = names;
        NpcIds = shopNpcs.Values.SelectMany(n => n).ToHashSet();
    }

    public static readonly CurrencyShopIndex Empty = new([], [], [], [], []);

    /// <summary>Every NPC that opens a currency shop, placed or not: the ones worth learning the position of.</summary>
    public IReadOnlySet<uint> NpcIds { get; }

    public int ItemCount => byItem.Count;
    public int ShopCount => byShop.Count;

    /// <summary>True when some reachable currency shop hands this item out.</summary>
    public bool Sells(uint itemId) => byItem.ContainsKey(itemId);

    /// <summary>Every exchange that gives the item, in shop and row order.</summary>
    public IReadOnlyList<ShopEntry> For(uint itemId) => byItem.GetValueOrDefault(itemId) ?? [];

    /// <summary>
    /// The exchange a Buy List entry chose. A patch can move rows inside a shop, so when the saved row no longer gives
    /// the item, the shop's one other row that does is used. With none, or more than one, the answer is null and the
    /// player picks again: the plugin never guesses between offers.
    /// </summary>
    public ShopEntry? Find(uint shopId, int index, uint itemId, bool hq)
    {
        if (!byShop.TryGetValue(shopId, out var entries)) return null;
        if (entries.FirstOrDefault(e => e.Index == index && e.ItemId == itemId && e.Hq == hq) is { } exact) return exact;
        var same = entries.Where(e => e.ItemId == itemId && e.Hq == hq).ToList();
        return same.Count == 1 ? same[0] : null;
    }

    /// <summary>NPCs that open the shop, each with its Level placements plus the positions seen in game.</summary>
    public IReadOnlyList<ShopNpc> NpcsFor(uint shopId, IReadOnlyDictionary<uint, IReadOnlyList<VendorPlace>>? learned = null)
    {
        var result = new List<ShopNpc>();
        foreach (var npc in shopNpcs.GetValueOrDefault(shopId) ?? [])
        {
            var placed = places.GetValueOrDefault(npc) ?? [];
            var seen = (learned?.GetValueOrDefault(npc) ?? []).Where(s => placed.All(p => p.TerritoryId != s.TerritoryId)).ToList();
            result.Add(new(npc, names.GetValueOrDefault(npc, $"NPC {npc}"), [.. placed, .. seen], placed.Length == 0 && seen.Count > 0));
        }
        // Somewhere to go comes first, and a zone the game's teleport reaches before one it does not.
        return result.OrderBy(n => n.Places.Count == 0).ThenBy(n => !n.Places.Any(p => p.HasAetheryte))
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <param name="npcShops">Every (NPC, shop) pair, after following the NPC's menus to the shops they open.</param>
    public static CurrencyShopIndex Build(IEnumerable<ShopEntry> entries, IEnumerable<(uint Npc, uint Shop)> npcShops,
        IEnumerable<(uint Npc, VendorPlace Place)> placements, Func<uint, string> npcName)
    {
        var shopNpcs = new Dictionary<uint, List<uint>>();
        var names = new Dictionary<uint, string>();
        foreach (var (npc, shop) in npcShops.Distinct())
        {
            (shopNpcs.TryGetValue(shop, out var list) ? list : shopNpcs[shop] = []).Add(npc);
            if (!names.ContainsKey(npc)) names[npc] = npcName(npc);
        }
        var byItem = new Dictionary<uint, List<ShopEntry>>();
        var byShop = new Dictionary<uint, List<ShopEntry>>();
        foreach (var entry in entries.Where(e => e.ItemId != 0 && e.ReceiveCount > 0 && shopNpcs.ContainsKey(e.ShopId))
                     .OrderBy(e => e.ShopId).ThenBy(e => e.Index))
        {
            (byItem.TryGetValue(entry.ItemId, out var items) ? items : byItem[entry.ItemId] = []).Add(entry);
            (byShop.TryGetValue(entry.ShopId, out var rows) ? rows : byShop[entry.ShopId] = []).Add(entry);
        }
        var places = placements.Where(p => names.ContainsKey(p.Npc)).GroupBy(p => p.Npc)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Place).DistinctBy(p => p.TerritoryId).ToArray());
        return new(byItem, byShop, shopNpcs, places, names);
    }
}

/// <summary>What a Buy List entry needs from a currency shop, against what the player holds (M20, D-125).</summary>
/// <param name="Exchanges">How many times the row must be bought to cover the units wanted.</param>
/// <param name="Total">The cost of all of them, for each currency.</param>
/// <param name="Short">For each currency the player holds too little of, how much is missing.</param>
/// <param name="Affordable">How many exchanges the held currencies cover now, never more than <paramref name="Exchanges"/>.</param>
public sealed record CurrencyNeed(int Exchanges, IReadOnlyList<CurrencyAmount> Total, IReadOnlyList<CurrencyAmount> Short,
    int Affordable)
{
    /// <param name="unitsWanted">Units still wanted; 0 or less needs nothing.</param>
    /// <param name="receiveCount">Units one exchange gives. An exchange cannot be split, so the last one may overshoot.</param>
    /// <param name="held">How much of a currency the player holds.</param>
    public static CurrencyNeed For(int unitsWanted, uint receiveCount, IReadOnlyList<CurrencyAmount> costs, Func<uint, long> held)
    {
        if (unitsWanted <= 0 || receiveCount == 0 || costs.Count == 0) return new(0, [], [], 0);
        var exchanges = (int)Math.Min(int.MaxValue, ((long)unitsWanted + receiveCount - 1) / receiveCount);
        var total = new List<CurrencyAmount>();
        var missing = new List<CurrencyAmount>();
        long affordable = exchanges;
        foreach (var cost in costs)
        {
            var need = (ulong)cost.Amount * (ulong)exchanges;
            var have = (ulong)Math.Max(0, held(cost.ItemId));
            total.Add(new(cost.ItemId, (uint)Math.Min(need, uint.MaxValue)));
            if (have < need) missing.Add(new(cost.ItemId, (uint)Math.Min(need - have, uint.MaxValue)));
            affordable = Math.Min(affordable, (long)(have / cost.Amount));
        }
        return new(exchanges, total, missing, (int)affordable);
    }
}

/// <summary>
/// The currencies a run was approved to spend (M20, D-125): the currency twin of the gil run ledger. A spend is
/// reserved before the purchase is sent and is never handed back, so an uncertain purchase cannot be spent twice.
/// </summary>
public sealed class CurrencyLedger(IReadOnlyDictionary<uint, uint> approved)
{
    private readonly Dictionary<uint, ulong> spent = [];

    public ulong Spent(uint currency) => spent.GetValueOrDefault(currency);

    /// <summary>What is still approved for a currency; 0 for one that was never approved.</summary>
    public ulong Left(uint currency) => approved.TryGetValue(currency, out var cap) && cap > Spent(currency) ? cap - Spent(currency) : 0;

    /// <summary>True when one exchange at these costs stays inside every approved total.</summary>
    public bool Fits(IReadOnlyList<CurrencyAmount> costs) => costs.Count > 0 && costs.All(c => c.Amount <= Left(c.ItemId));

    /// <summary>Reserves one exchange. Throws rather than pass an approved total: the caller checks <see cref="Fits"/> first.</summary>
    public void Reserve(IReadOnlyList<CurrencyAmount> costs)
    {
        if (!Fits(costs)) throw new InvalidOperationException("This exchange would pass a currency total you approved.");
        foreach (var cost in costs) spent[cost.ItemId] = Spent(cost.ItemId) + cost.Amount;
    }
}
