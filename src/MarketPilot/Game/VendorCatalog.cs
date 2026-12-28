using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Enums;
using Lumina.Excel.Sheets;
using MarketPilot.Core.Vendors;

namespace MarketPilot.Game;

/// <summary>
/// Reads the installed shop, NPC and placement sheets into a <see cref="VendorIndex"/> (M12, D-090), and learns where
/// the vendors the Level sheet does not place actually stand as the player passes them (D-091). Every member used was
/// checked against the installed Lumina sheets. Reading the sheets takes about
/// half a second in game, so it runs once, in the background, the first time anything asks.
/// </summary>
public sealed class VendorCatalog(Plugin plugin)
{
    /// <summary>A Level row of this type places an event NPC (ENpcBase) in a zone; the only type vendors use.</summary>
    private const byte NpcPlacement = 8;

    private Task<(VendorIndex Index, HashSet<uint> Aetherytes)>? building;
    private Dictionary<uint, IReadOnlyList<VendorPlace>>? learned;
    private DateTimeOffset nextLook;

    public string Status { get; private set; } = "Vendor data not loaded yet.";

    /// <summary>The index once built; empty (and building) until then.</summary>
    public VendorIndex Index
    {
        get
        {
            building ??= Task.Run(Build);
            if (building.IsCompletedSuccessfully) return building.Result.Index;
            if (building.IsFaulted) Status = "Vendor data could not be read: " + building.Exception?.GetBaseException().Message;
            return VendorIndex.Empty;
        }
    }

    public IReadOnlyList<VendorOffer> OffersFor(uint itemId) => Index.For(itemId, Learned());

    /// <summary>Positions seen in game, by NPC. Currency-shop NPCs are watched and kept here too (M20a, D-125).</summary>
    public IReadOnlyDictionary<uint, IReadOnlyList<VendorPlace>> LearnedPlaces => Learned();
    public bool LocationUnknown(uint itemId) => Index.LocationUnknown(itemId, Learned());

    private IReadOnlyDictionary<uint, IReadOnlyList<VendorPlace>> Learned()
    {
        if (learned != null || building is not { IsCompletedSuccessfully: true } built) return learned ?? new();
        learned = plugin.Configuration.VendorSpots.Values.GroupBy(s => s.NpcId).ToDictionary(g => g.Key,
            g => (IReadOnlyList<VendorPlace>)g.Select(s => Place(s.Territory, s.X, s.Y, s.Z, built.Result.Aetherytes)).ToList());
        return learned;
    }

    private static VendorPlace Place(uint territory, float x, float y, float z, HashSet<uint> aetherytes) => new(territory,
        Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.PlaceName.ValueNullable?.Name.ExtractText()
            is { Length: > 0 } zone ? zone : $"#{territory}", x, y, z, aetherytes.Contains(territory));

    /// <summary>
    /// Every couple of seconds, notes vendor NPCs standing near the player: object-table reads only, nothing targeted
    /// or interacted with. A new NPC or zone, or a move of more than five yalms, is saved and logged.
    /// </summary>
    public void Observe()
    {
        if (DateTimeOffset.UtcNow < nextLook || building is not { IsCompletedSuccessfully: true } built ||
            plugin.CurrentCharacter == null) return;
        nextLook = DateTimeOffset.UtcNow.AddSeconds(2);
        var territory = Plugin.ClientState.TerritoryType;
        if (territory == 0) return;
        var spots = plugin.Configuration.VendorSpots;
        // Currency-shop NPCs too, once their sheets have been read (M20a, D-125): the Level sheet places only some of them.
        var currencyNpcs = plugin.CurrencyShops.NpcIdsIfBuilt;
        foreach (var npc in Plugin.ObjectTable.Where(o => o.ObjectKind == ObjectKind.EventNpc &&
                     (built.Result.Index.Npcs.Contains(o.BaseId) || currencyNpcs.Contains(o.BaseId))))
        {
            var key = $"{npc.BaseId}:{territory}";
            if (spots.TryGetValue(key, out var known) &&
                Vector3.Distance(new(known.X, known.Y, known.Z), npc.Position) < 5) continue;
            spots[key] = new VendorSpot { NpcId = npc.BaseId, Territory = territory, X = npc.Position.X, Y = npc.Position.Y,
                Z = npc.Position.Z, SeenAt = DateTimeOffset.UtcNow };
            learned = null;
            plugin.MarkDirty();
            plugin.Decisions.Record("Vendor", "Position learned",
                $"{npc.Name.TextValue} in territory {territory} at {npc.Position.X:F0}, {npc.Position.Z:F0}.");
        }
    }

    private (VendorIndex, HashSet<uint>) Build()
    {
        Status = "Reading vendor data from the game files…";
        var clock = Stopwatch.StartNew();
        var data = Plugin.DataManager;

        var rows = new List<ShopRow>();
        foreach (var shop in data.GetSubrowExcelSheet<GilShopItem>())
            foreach (var row in shop)
                rows.Add(new(row.RowId, row.Item.RowId, row.QuestRequired.Any(q => q.RowId != 0)));
        var shops = rows.Select(r => r.ShopId).ToHashSet();

        // An NPC opens a shop directly, through a PreHandler, or from a TopicSelect menu whose entries may be either.
        var preHandlers = data.GetExcelSheet<PreHandler>();
        var topics = data.GetExcelSheet<TopicSelect>();
        IEnumerable<uint> Opens(uint id)
        {
            if (shops.Contains(id)) yield return id;
            if (preHandlers.GetRowOrDefault(id) is { } pre && shops.Contains(pre.Target.RowId)) yield return pre.Target.RowId;
            if (topics.GetRowOrDefault(id) is not { } topic) yield break;
            foreach (var entry in topic.Shop)
            {
                if (shops.Contains(entry.RowId)) yield return entry.RowId;
                if (preHandlers.GetRowOrDefault(entry.RowId) is { } inner && shops.Contains(inner.Target.RowId))
                    yield return inner.Target.RowId;
            }
        }
        var npcShops = new List<(uint, uint)>();
        foreach (var npc in data.GetExcelSheet<ENpcBase>())
            foreach (var handler in npc.ENpcData)
                if (handler.RowId != 0)
                    foreach (var shop in Opens(handler.RowId)) npcShops.Add((npc.RowId, shop));
        var vendors = npcShops.Select(p => p.Item1).ToHashSet();

        var withAetheryte = data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>().Where(a => a.IsAetheryte)
            .Select(a => a.Territory.RowId).ToHashSet();
        var placements = new List<(uint, VendorPlace)>();
        foreach (var level in data.GetExcelSheet<Level>())
        {
            if (level.Type != NpcPlacement || !vendors.Contains(level.Object.RowId)) continue;
            placements.Add((level.Object.RowId, Place(level.Territory.RowId, level.X, level.Y, level.Z, withAetheryte)));
        }

        var names = data.GetExcelSheet<ENpcResident>();
        var items = data.GetExcelSheet<Item>();
        var index = VendorIndex.Build(rows, npcShops, placements,
            npc => names.GetRowOrDefault(npc)?.Singular.ExtractText() is { Length: > 0 } name ? name : $"NPC {npc}",
            item => items.GetRowOrDefault(item)?.PriceMid ?? 0);
        Status = $"{index.ItemCount:N0} items sold by NPCs for gil.";
        Plugin.Log.Information($"[Vendors] {rows.Count:N0} shop rows, {vendors.Count:N0} vendor NPCs, " +
            $"{placements.Count:N0} placements, {index.ItemCount:N0} items, in {clock.ElapsedMilliseconds:N0} ms.");
        return (index, withAetheryte);
    }
}
