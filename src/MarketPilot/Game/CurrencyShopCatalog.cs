using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using MarketPilot.Core.Config;
using MarketPilot.Core.Shops;
using MarketPilot.Core.Vendors;

namespace MarketPilot.Game;

/// <summary>One exchange with its costs worked out, and the NPCs that open its shop.</summary>
/// <param name="Costs">The real currencies one exchange takes, or null when <paramref name="Unsupported"/> says why not.</param>
/// <param name="UsesScripIndex">
/// A cost came through the scrip index, which no sheet resolves (D-125). Until the M20a checklist has compared it
/// with a shop window, the currency named for it is unconfirmed, and the window says so.
/// </param>
public sealed record ShopOffer(ShopEntry Entry, IReadOnlyList<CurrencyAmount>? Costs, string? Unsupported,
    IReadOnlyList<ShopNpc> Npcs, bool UsesScripIndex);

/// <summary>
/// Reads the installed currency-shop sheets into a <see cref="CurrencyShopIndex"/>, and answers what the player holds
/// (M20a, D-125). Read-only: sheet reads, counters and the object table. Nothing here talks to an NPC, opens a window
/// or buys. Every member used was checked against the installed libraries; what the counters mean is checked in game by the
/// M20a checklist. The sheets are read once, in the background, the first time anything asks.
/// </summary>
public sealed unsafe class CurrencyShopCatalog(Plugin plugin)
{
    /// <summary>A Level row of this type places an event NPC (ENpcBase) in a zone, as for gil vendors (D-090).</summary>
    private const byte NpcPlacement = 8;

    private sealed record Built(CurrencyShopIndex Index, Dictionary<uint, uint> Tomestones);

    private Task<Built>? building;

    public string Status { get; private set; } = "Currency shop data not loaded yet.";

    /// <summary>The sheets have been read. Until then every lookup answers "nothing".</summary>
    public bool Ready => building is { IsCompletedSuccessfully: true };

    /// <summary>The index once built; empty (and building) until then.</summary>
    public CurrencyShopIndex Index
    {
        get
        {
            building ??= Task.Run(Build);
            if (building.IsCompletedSuccessfully) return building.Result.Index;
            if (building.IsFaulted) Status = "Currency shop data could not be read: " + building.Exception?.GetBaseException().Message;
            return CurrencyShopIndex.Empty;
        }
    }

    /// <summary>The currency-shop NPCs, without starting the read: for the position watcher, which must stay cheap.</summary>
    public IReadOnlySet<uint> NpcIdsIfBuilt => Ready ? building!.Result.Index.NpcIds : EmptyNpcs;
    private static readonly HashSet<uint> EmptyNpcs = [];

    private readonly Dictionary<(uint Shop, int Index, uint Item, bool Hq), (ShopOffer Offer, DateTimeOffset At)> cache = [];

    public IReadOnlyList<ShopOffer> OffersFor(uint itemId) => Index.For(itemId).Select(Offer).ToList();

    /// <summary>The exchange a Buy List entry chose, or null when the data is not read yet or the exchange is gone.</summary>
    public ShopOffer? OfferOf(BuyItem item) =>
        Index.Find(item.ShopId, item.ShopEntry, item.ItemId, item.Hq) is { } entry ? Offer(entry) : null;

    private ShopOffer Offer(ShopEntry entry)
    {
        var key = (entry.ShopId, entry.Index, entry.ItemId, entry.Hq);
        // The window asks for every row every frame; NPC positions and scrips change far more slowly than that.
        if (cache.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(2)) return hit.Offer;
        var (costs, why) = ShopCosts.Resolve(entry, building!.Result.Tomestones, ScripItem);
        var offer = new ShopOffer(entry, costs, why, Index.NpcsFor(entry.ShopId, plugin.Vendors.LearnedPlaces),
            entry.Costs.Any(c => c.CostType == ShopCosts.Scrip));
        cache[key] = (offer, DateTimeOffset.UtcNow);
        return offer;
    }

    private readonly Dictionary<uint, uint> scrips = [];

    /// <summary>
    /// A scrip index as an item. No sheet holds this (D-125); CurrencyManager.GetItemIdBySpecialId is the game's own
    /// answer for "special" currency ids, and whether the scrip index is one of those is what the checklist proves. An
    /// answer that is not a named item is treated as no answer.
    /// </summary>
    private uint ScripItem(uint index)
    {
        if (index is 0 or > byte.MaxValue || plugin.CurrentCharacter == null) return 0;
        if (scrips.TryGetValue(index, out var known)) return known;
        var manager = CurrencyManager.Instance();
        if (manager == null) return 0;
        var item = manager->GetItemIdBySpecialId((byte)index);
        if (item == 0 || plugin.Items.Get(item) is not { Name.Length: > 0 }) return 0;
        return scrips[index] = item;
    }

    /// <summary>
    /// How much of a currency the player holds. Currencies the game keeps in its currency manager (tomestones, scrips,
    /// seals) are read there; anything else is an ordinary item in the bags.
    /// </summary>
    public long Held(uint currency)
    {
        if (currency == 0 || plugin.CurrentCharacter == null) return 0;
        var manager = CurrencyManager.Instance();
        if (manager != null && manager->HasItem(currency)) return manager->GetItemCount(currency);
        var inventory = InventoryManager.Instance();
        return inventory == null ? 0 : Math.Max(0, inventory->GetInventoryItemCount(currency, false, false, false, 0));
    }

    /// <summary>
    /// The most of a currency the player can hold, or 0 when that is not known. The currency manager answers for what it
    /// tracks. It does not track tomestones (seen 2026-11-28, D-127): for those the item's stack size is the limit,
    /// 2,000 for every tomestone in the installed data. A token in the bags has no such limit.
    /// </summary>
    public uint Limit(uint currency)
    {
        if (currency == 0 || plugin.CurrentCharacter == null) return 0;
        var manager = CurrencyManager.Instance();
        if (manager != null && manager->HasItem(currency)) return manager->GetItemMaxCount(currency);
        return Ready && building!.Result.Tomestones.ContainsValue(currency) && plugin.Items.Get(currency) is { } item ? item.StackSize : 0;
    }

    public string CurrencyName(uint currency) => plugin.Items.Get(currency) is { Name.Length: > 0 } item ? item.Name : $"item #{currency}";

    /// <summary>A name short enough for a table cell: the tomestone's own name without its long lead-in.</summary>
    public string ShortName(uint currency)
    {
        const string lead = "Allagan Tomestone of ";
        var name = CurrencyName(currency);
        return name.StartsWith(lead, StringComparison.Ordinal) ? name[lead.Length..] : name;
    }

    /// <summary>Why the player cannot use this exchange yet, or null. Only a quest is checked; see <see cref="AchievementNote"/>.</summary>
    public string? Locked(ShopEntry entry)
    {
        if (entry.QuestId == 0 || plugin.CurrentCharacter == null || QuestManager.IsQuestComplete(entry.QuestId)) return null;
        var name = Plugin.DataManager.GetExcelSheet<Quest>().GetRowOrDefault(entry.QuestId)?.Name.ExtractText();
        return $"Needs the quest \"{(name is { Length: > 0 } ? name : "#" + entry.QuestId)}\".";
    }

    /// <summary>An achievement the exchange needs. Whether the player has it is not checked, so this is a note, not a lock.</summary>
    public string? AchievementNote(ShopEntry entry)
    {
        if (entry.AchievementId == 0) return null;
        var name = Plugin.DataManager.GetExcelSheet<Achievement>().GetRowOrDefault(entry.AchievementId)?.Name.ExtractText();
        return $"Needs the achievement \"{(name is { Length: > 0 } ? name : "#" + entry.AchievementId)}\" (not checked).";
    }

    /// <summary>
    /// Temporary, for the M20a checklist: everything known about an item's exchanges and the raw counters behind the
    /// held amounts, so each can be compared with the shop window. Removed before release, like the probes of M16.
    /// </summary>
    public IReadOnlyList<string> Describe(uint itemId)
    {
        var name = plugin.Items.Get(itemId)?.Name ?? $"#{itemId}";
        if (!Ready) { _ = Index; return [$"{name}: currency shop data is still being read ({Status}). Try again in a moment."]; }
        var offers = OffersFor(itemId);
        if (offers.Count == 0) return [$"{name}: no currency shop that an NPC opens gives this item."];
        var lines = new List<string> { $"{name} (#{itemId}): {offers.Count} exchange(s)." };
        var manager = CurrencyManager.Instance();
        var inventory = InventoryManager.Instance();
        foreach (var offer in offers)
        {
            var e = offer.Entry;
            var raw = string.Join(" + ", e.Costs.Select(c => $"{c.Amount:N0} of id {c.CostId} (type {c.CostType})"));
            var cost = offer.Costs == null ? "UNSUPPORTED: " + offer.Unsupported
                : string.Join(" + ", offer.Costs.Select(c => $"{c.Amount:N0} {CurrencyName(c.ItemId)} (#{c.ItemId})"));
            lines.Add($"Shop {e.ShopId} row {e.Index} \"{e.ShopName}\": {e.ReceiveCount}x {(e.Hq ? "HQ" : "NQ")} for {cost}. Raw: {raw}." +
                (Locked(e) is { } locked ? " " + locked : "") + (AchievementNote(e) is { } note ? " " + note : ""));
            lines.Add("   NPCs: " + (offer.Npcs.Count == 0 ? "none" : string.Join("; ", offer.Npcs.Select(n => $"{n.Name} (#{n.NpcId}) " +
                (n.Places.Count == 0 ? "position unknown" : string.Join(", ", n.Places.Select(p => p.Zone))) + (n.Learned ? " (seen in game)" : "")))));
            foreach (var c in offer.Costs ?? [])
                lines.Add($"   {CurrencyName(c.ItemId)}: held {Held(c.ItemId):N0}, limit {Limit(c.ItemId):N0}. Counters: " +
                    (manager == null ? "no currency manager" : $"HasItem {manager->HasItem(c.ItemId)}, GetItemCount " +
                        $"{manager->GetItemCount(c.ItemId):N0}, GetItemMaxCount {manager->GetItemMaxCount(c.ItemId):N0}, " +
                        $"GetItemCountRemaining {manager->GetItemCountRemaining(c.ItemId):N0}") +
                    (inventory == null ? "" : $"; GetInventoryItemCount {inventory->GetInventoryItemCount(c.ItemId, false, false, false, 0):N0}, " +
                        $"GetTomestoneCount {inventory->GetTomestoneCount(c.ItemId):N0}") + ".");
        }
        return lines;
    }

    private Built Build()
    {
        Status = "Reading currency shop data from the game files…";
        var clock = Stopwatch.StartNew();
        var data = Plugin.DataManager;

        var entries = new List<ShopEntry>();
        foreach (var shop in data.GetExcelSheet<SpecialShop>())
        {
            var name = shop.Name.ExtractText();
            if (name.Length == 0) name = $"Currency shop #{shop.RowId}";
            var position = -1;
            foreach (var row in shop.Item)
            {
                position++;
                var gives = row.ReceiveItems.Where(r => r.Item.RowId != 0 && r.ReceiveCount > 0)
                    .Select(r => (Item: r.Item.RowId, r.ReceiveCount, r.ReceiveHq)).ToArray();
                if (gives.Length == 0) continue;
                var costs = row.ItemCosts.Where(c => c.CurrencyCost != 0)
                    .Select(c => new ShopCost(c.CostType, c.ItemCost.RowId, c.CurrencyCost, c.CollectabilityCost)).ToArray();
                var quest = row.Quest.RowId != 0 ? row.Quest.RowId : shop.Quest.RowId;
                foreach (var give in gives)
                    entries.Add(new(shop.RowId, position, name, give.Item, give.ReceiveHq, give.ReceiveCount, costs, quest,
                        row.AchievementUnlock.RowId, gives.Where(g => g.Item != give.Item).Select(g => g.Item).FirstOrDefault()));
            }
        }
        var shops = entries.Select(e => e.ShopId).ToHashSet();

        // An NPC opens a currency shop directly, through a PreHandler, from a TopicSelect menu, through an inclusion shop
        // (category, then series) or from a CustomTalk script. Counted over the installed data on 2026-11-28 (D-125).
        var preHandlers = data.GetExcelSheet<PreHandler>();
        var topics = data.GetExcelSheet<TopicSelect>();
        var inclusion = data.GetExcelSheet<InclusionShop>();
        var customTalk = data.GetExcelSheet<CustomTalk>();
        var series = data.GetSubrowExcelSheet<InclusionShopSeries>().SelectMany(rows => rows).GroupBy(r => r.RowId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.SpecialShop.RowId).Where(shops.Contains).ToArray());
        var npcShops = new List<(uint, uint)>();
        void Follow(uint npc, uint id, int depth)
        {
            if (id == 0 || depth > 3) return;
            if (shops.Contains(id)) npcShops.Add((npc, id));
            if (preHandlers.GetRowOrDefault(id) is { } pre) Follow(npc, pre.Target.RowId, depth + 1);
            if (topics.GetRowOrDefault(id) is { } topic)
                foreach (var entry in topic.Shop) Follow(npc, entry.RowId, depth + 1);
            if (inclusion.GetRowOrDefault(id) is { } inc)
                foreach (var category in inc.Category)
                    if (category.ValueNullable is { } cat)
                        foreach (var shop in series.GetValueOrDefault(cat.InclusionShopSeries.RowId) ?? [])
                            npcShops.Add((npc, shop));
            if (customTalk.GetRowOrDefault(id) is { } talk)
            {
                if (shops.Contains(talk.SpecialLinks.RowId)) npcShops.Add((npc, talk.SpecialLinks.RowId));
                foreach (var script in talk.Script)
                    if (shops.Contains(script.ScriptArg)) npcShops.Add((npc, script.ScriptArg));
            }
        }
        foreach (var npc in data.GetExcelSheet<ENpcBase>())
            foreach (var handler in npc.ENpcData)
                Follow(npc.RowId, handler.RowId, 0);
        var npcs = npcShops.Select(p => p.Item1).ToHashSet();

        var withAetheryte = data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>().Where(a => a.IsAetheryte)
            .Select(a => a.Territory.RowId).ToHashSet();
        var territories = data.GetExcelSheet<TerritoryType>();
        var placements = new List<(uint, VendorPlace)>();
        foreach (var level in data.GetExcelSheet<Level>())
        {
            if (level.Type != NpcPlacement || !npcs.Contains(level.Object.RowId)) continue;
            var territory = level.Territory.RowId;
            var zone = territories.GetRowOrDefault(territory)?.PlaceName.ValueNullable?.Name.ExtractText();
            placements.Add((level.Object.RowId, new(territory, zone is { Length: > 0 } ? zone : $"#{territory}",
                level.X, level.Y, level.Z, withAetheryte.Contains(territory))));
        }

        // Tomestones row 0 is every retired tomestone; rows above it name the ones shops still take.
        var tomestones = new Dictionary<uint, uint>();
        foreach (var row in data.GetExcelSheet<TomestonesItem>())
            if (row.Tomestones.RowId != 0 && row.Item.RowId != 0) tomestones[row.Tomestones.RowId] = row.Item.RowId;

        var names = data.GetExcelSheet<ENpcResident>();
        var index = CurrencyShopIndex.Build(entries, npcShops, placements,
            npc => names.GetRowOrDefault(npc)?.Singular.ExtractText() is { Length: > 0 } name ? name : $"NPC {npc}");
        Status = $"{index.ItemCount:N0} items from {index.ShopCount:N0} currency shops.";
        Plugin.Log.Information($"[CurrencyShops] {entries.Count:N0} exchange rows, {index.ShopCount:N0} shops, {npcs.Count:N0} NPCs, " +
            $"{placements.Count:N0} placements, {tomestones.Count} tomestones, {index.ItemCount:N0} items, in {clock.ElapsedMilliseconds:N0} ms.");
        return new(index, tomestones);
    }
}
