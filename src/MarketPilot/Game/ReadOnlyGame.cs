using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Chat;
using Dalamud.Game.Inventory;
using Dalamud.Game.Network.Structures;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using MarketPilot.Core.Game;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Game;

/// <summary>Observes loaded data only. Never opens addons, requests game data, or changes inventory.</summary>
public sealed class ReadOnlyGame : IDisposable
{
    private readonly Plugin plugin;
    private readonly PriceCommand pricing;
    private readonly ConcurrentQueue<(uint Id, int[] Values, ulong Character, string World, DateTimeOffset Time)> notices = new();
    private readonly ConcurrentQueue<MarketTaxSnapshot> taxes = new();
    private readonly Dictionary<ulong, RetainerSnapshot> retainers = [];
    private readonly Dictionary<(uint, bool), MarketSnapshot> markets = [];
    private CancellationTokenSource? comparisonCancellation;
    private Task<Dictionary<(uint, bool), MarketSnapshot>>? comparison;
    private ulong characterId;
    private ulong comparisonCharacterId;
    private string world = "";
    private ulong activeRetainer;
    private DateTimeOffset nextRead;
    private bool readFailed;
    public InventoryRow[] Inventory { get; private set; } = [];

    /// <summary>The crystal container, kept apart from <see cref="Inventory"/> so selling still sees only the main bags.</summary>
    public InventoryRow[] Crystals { get; private set; } = [];

    /// <summary>The Armoury Chest, for held-stock counts only: selling never lists from it (D-130).</summary>
    public InventoryRow[] Armoury { get; private set; } = [];

    private static readonly GameInventoryType[] ArmouryTabs =
    [
        GameInventoryType.ArmoryMainHand, GameInventoryType.ArmoryOffHand, GameInventoryType.ArmoryHead, GameInventoryType.ArmoryBody,
        GameInventoryType.ArmoryHands, GameInventoryType.ArmoryLegs, GameInventoryType.ArmoryFeets, GameInventoryType.ArmoryEar,
        GameInventoryType.ArmoryNeck, GameInventoryType.ArmoryWrist, GameInventoryType.ArmoryRings, GameInventoryType.ArmorySoulCrystal,
    ];

    /// <summary>Last saddlebag and retainer stock (D-089). Read-only captures; never opens anything.</summary>
    public StockStore Stock { get; }
    private DateTimeOffset nextStockSave;
    private (ulong Retainer, string Signature)? pendingRetainerStock;

    /// <summary>The saddlebag was loaded at the last read, so its count is live rather than remembered.</summary>
    public bool SaddlebagLive { get; private set; }
    public ulong CharacterId => characterId;
    public IReadOnlyCollection<RetainerSnapshot> Retainers => retainers.Values;
    public SaleHistoryStore History { get; }

    // The history setting as last seen, and since when: applied only once it has settled, so typing 365 never passes
    // through 3 and deletes everything older than three days (D-109).
    private int historyDays;
    private DateTimeOffset historyDaysSince;
    private DateTimeOffset nextHistoryTrim;
    private static readonly TimeSpan HistorySettle = TimeSpan.FromSeconds(5);
    /// <summary>Persisted roster and last observed listings for the Retainers tab. Display only (D-042).</summary>
    public RetainerStore Roster { get; }
    private DateTimeOffset nextRosterSave;
    public string Status { get; private set; } = "Log in, then visit each retainer to capture its listings.";
    public string ComparisonStatus { get; private set; } = "Market comparisons not requested.";
    public bool Comparing => comparison != null;
    public DateTimeOffset? LastComparisonAt { get; private set; }
    public DateTimeOffset? InventoryReadAt { get; private set; }
    public MarketSnapshot? MarketFor(uint id, bool hq) => markets.GetValueOrDefault((id, hq));

    public ReadOnlyGame(Plugin plugin, PriceCommand pricing)
    {
        this.plugin = plugin;
        this.pricing = pricing;
        History = new SaleHistoryStore(Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "sale-history.json"))
        {
            KeepDays = Math.Max(0, plugin.Configuration.SaleHistoryDays),
        };
        historyDays = History.KeepDays;
        TrimHistory();
        Roster = new RetainerStore(Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "retainers.json"));
        Stock = new StockStore(Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "stock.json"));
        Plugin.ChatGui.LogMessage += OnLogMessage;
        Plugin.MarketBoard.TaxRatesReceived += OnTaxRates;
    }

    private void OnTaxRates(IMarketTaxRates rates)
    {
        // Installed RetainerTown has no Tuliyollal member: unknown towns are intentionally unsupported.
        if (characterId == 0 || plugin.CurrentCharacter?.ContentId != characterId ||
            Plugin.PlayerState.CurrentWorld.RowId != Plugin.PlayerState.HomeWorld.RowId) return;
        taxes.Enqueue(new(world, DateTimeOffset.UtcNow, new DateTimeOffset(rates.ValidUntil.ToUniversalTime()), new()
        {
            [(byte)RetainerManager.RetainerTown.LimsaLominsa] = rates.LimsaLominsaTax,
            [(byte)RetainerManager.RetainerTown.Gridania] = rates.GridaniaTax,
            [(byte)RetainerManager.RetainerTown.Uldah] = rates.UldahTax,
            [(byte)RetainerManager.RetainerTown.Ishgard] = rates.IshgardTax,
            [(byte)RetainerManager.RetainerTown.Kugane] = rates.KuganeTax,
            [(byte)RetainerManager.RetainerTown.Crystarium] = rates.CrystariumTax,
            [(byte)RetainerManager.RetainerTown.OldSharlayan] = rates.SharlayanTax,
        }));
    }

    private void OnLogMessage(ILogMessage message)
    {
        if (message.LogMessageId is not (745 or 748) || message.ParameterCount < 5 || characterId == 0 ||
            plugin.CurrentCharacter?.ContentId != characterId) return;
        var values = new int[5];
        // Only the parameters with verified meanings are required; parameter 4 is not interpreted.
        foreach (var index in message.LogMessageId == 748 ? new[] { 1, 4 } : new[] { 1, 2, 4 })
            if (!message.TryGetIntParameter(index, out values[index])) return;
        notices.Enqueue((message.LogMessageId, values, characterId, world, DateTimeOffset.UtcNow));
    }

    private void SaveNotices()
    {
        while (taxes.TryDequeue(out var tax))
        {
            Roster.UpdateTaxes(tax);
            if (Roster.Taxes == tax)
                plugin.Decisions.Record("Sale tax", "Observed", $"{tax.World}, valid until {tax.ValidUntil.ToLocalTime():g}: " +
                    string.Join(", ", tax.Rates.Select(p => $"{(RetainerManager.RetainerTown)p.Key} {p.Value}%")));
        }
        while (notices.TryDequeue(out var notice))
        {
            var sale = SaleNotice.Decode(notice.Id, notice.Values, notice.Character, notice.World, notice.Time,
                id => plugin.Items.Get(id)?.Name);
            if (sale != null)
            {
                History.Add(sale);
                plugin.Decisions.Record("Sale", "Recorded", $"Confirmed game notice: {sale.Quantity} units, {sale.NetTotal} gil after fees.", sale.Name);
            }
        }
    }

    /// <summary>Why the last active-retainer capture was skipped, for settling diagnostics.</summary>
    public string? CaptureSkip { get; private set; }

    public void Update()
    {
        SaveNotices();
        KeepHistoryWithinSetting();
        var current = plugin.CurrentCharacter?.ContentId ?? 0;
        if (current != characterId)
        {
            comparisonCancellation?.Cancel();
            characterId = current;
            world = current == 0 ? "" : Worlds.HomeName;
            Inventory = []; Crystals = []; Armoury = []; retainers.Clear(); markets.Clear(); activeRetainer = 0;
            SaddlebagLive = false; pendingRetainerStock = null; stockLogged.Clear();
            InventoryReadAt = null; readFailed = false;
            ComparisonStatus = "Market comparisons not requested for this character.";
            Status = current == 0 ? "Log in to observe inventory and retainers." : "Visit each retainer to capture its listings.";
        }
        if (comparison is { IsCompleted: true })
        {
            try
            {
                var results = comparison.GetAwaiter().GetResult();
                if (comparisonCharacterId == characterId)
                {
                    foreach (var pair in results) markets[pair.Key] = pair.Value;
                    LastComparisonAt = DateTimeOffset.UtcNow;
                    ComparisonStatus = $"Checked {results.Count} item/quality pairs. Upload times may be older than this check.";
                }
            }
            catch (OperationCanceledException) { ComparisonStatus = "Comparison cancelled."; }
            catch (Exception ex) { ComparisonStatus = "Comparison failed: " + ex.Message; }
            comparison = null;
            comparisonCancellation?.Dispose(); comparisonCancellation = null;
        }
        if (current == 0 || readFailed || DateTimeOffset.UtcNow < nextRead) return;
        nextRead = DateTimeOffset.UtcNow.AddSeconds(1);
        // Captures run every second at the bell; write the roster file at most every 10 seconds.
        if (Roster.Dirty && DateTimeOffset.UtcNow >= nextRosterSave) { Roster.Save(); nextRosterSave = DateTimeOffset.UtcNow.AddSeconds(10); }
        if (Stock.Dirty && DateTimeOffset.UtcNow >= nextStockSave) { Stock.Save(); nextStockSave = DateTimeOffset.UtcNow.AddSeconds(10); }
        try { Capture(); }
        catch (Exception ex)
        {
            readFailed = true;
            Status = "Read stopped after an unexpected state. Reload the plugin to retry. " + ex.Message;
            plugin.Decisions.Record("Observe", "Stopped", Status);
            plugin.EmergencyStop("Unexpected inventory observation state");
        }
    }

    /// <summary>Reads the game's retainer roster (verified RetainerManager fields). Skips while any row is incomplete.</summary>
    private unsafe void ReadRoster(RetainerManager* manager)
    {
        var roster = new List<(ulong, string, bool, uint, int)>();
        for (uint i = 0; i < manager->GetRetainerCount(); i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0 || string.IsNullOrWhiteSpace(retainer->NameString)) return;
            roster.Add((retainer->RetainerId, retainer->NameString, retainer->Available, retainer->Gil, retainer->MarketItemCount));
        }
        Roster.UpdateRoster(characterId, roster);
    }

    /// <summary>Held units by source: live bags and crystals plus the saddlebag and retainers as last seen (D-089).</summary>
    public StockBreakdown StockOf(uint itemId, bool hq, StockOptions options) => StockCount.Of(itemId, hq,
        Inventory.Where(r => r.ItemId == itemId && r.Hq == hq).Sum(r => (long)r.Quantity),
        Crystals.Where(r => r.ItemId == itemId && r.Hq == hq).Sum(r => (long)r.Quantity),
        Stock.For(characterId), options, DateTimeOffset.UtcNow,
        Armoury.Where(r => r.ItemId == itemId && r.Hq == hq).Sum(r => (long)r.Quantity));

    /// <summary>The saddlebag and retainer part only, which a buy run fixes at start.</summary>
    public long StoredStockOf(uint itemId, bool hq, StockOptions options) =>
        StockCount.StoredTotal(itemId, hq, Stock.For(characterId), options, DateTimeOffset.UtcNow);

    private List<InventoryRow> Rows(GameInventoryType type)
    {
        var rows = new List<InventoryRow>();
        foreach (var item in Plugin.GameInventory.GetInventoryItems(type))
            if (!item.IsEmpty && item.Quantity > 0 && plugin.Items.Get(item.BaseItemId) is { } info)
                rows.Add(new(info.Id, info.Name, item.IsHq, item.Quantity, type.ToString(), item.InventorySlot));
        return rows;
    }

    private static unsafe bool Loaded(InventoryType type)
    {
        var manager = InventoryManager.Instance();
        var container = manager == null ? null : manager->GetInventoryContainer(type);
        return container != null && container->IsLoaded;
    }

    private static StockItem[] Totals(IEnumerable<InventoryRow> rows) => rows.GroupBy(r => (r.ItemId, r.Hq))
        .Select(g => new StockItem(g.Key.ItemId, g.Key.Hq, g.Sum(r => (long)r.Quantity))).ToArray();

    /// <summary>
    /// Reads the saddlebag whenever the game has it loaded (D-089). The premium half joins when it is loaded too.
    /// Otherwise the last reading stands: the saddlebag only changes while it is open, and then it is loaded.
    /// </summary>
    private void CaptureSaddlebag()
    {
        SaddlebagLive = Loaded(InventoryType.SaddleBag1) && Loaded(InventoryType.SaddleBag2);
        if (!SaddlebagLive) return;
        var rows = Rows(GameInventoryType.SaddleBag1).Concat(Rows(GameInventoryType.SaddleBag2));
        if (Loaded(InventoryType.PremiumSaddleBag1) && Loaded(InventoryType.PremiumSaddleBag2))
            rows = rows.Concat(Rows(GameInventoryType.PremiumSaddleBag1)).Concat(Rows(GameInventoryType.PremiumSaddleBag2));
        Stock.Record(new(characterId, StockSnapshot.Saddlebag, 0, "Saddlebag", DateTimeOffset.UtcNow, Totals(rows)));
    }

    private static readonly (InventoryType Native, GameInventoryType Dalamud)[] RetainerPages =
    [
        (InventoryType.RetainerPage1, GameInventoryType.RetainerPage1), (InventoryType.RetainerPage2, GameInventoryType.RetainerPage2),
        (InventoryType.RetainerPage3, GameInventoryType.RetainerPage3), (InventoryType.RetainerPage4, GameInventoryType.RetainerPage4),
        (InventoryType.RetainerPage5, GameInventoryType.RetainerPage5), (InventoryType.RetainerPage6, GameInventoryType.RetainerPage6),
        (InventoryType.RetainerPage7, GameInventoryType.RetainerPage7),
    ];

    private string? lastStockSkip;
    private readonly HashSet<ulong> stockLogged = [];

    /// <summary>
    /// Reads the open retainer's inventory pages and crystals, read-only, during visits the plugin or the player already
    /// makes (D-089). Pages left over from the previous retainer must never be filed under this one, so a reading is
    /// accepted only when every page is loaded, its occupied slots match the game's own item count for this retainer,
    /// and two reads a second apart agree. Anything else records nothing and says why once.
    /// </summary>
    private unsafe void CaptureRetainerStock(ulong retainerId, string name)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null) return;
        foreach (var operation in inventory->PendingOperations) if (!operation.IsEmpty) { pendingRetainerStock = null; return; }
        // Pages load a moment after the retainer opens; not loaded is normal, so it is not logged.
        if (RetainerPages.Any(p => !Loaded(p.Native)) || !Loaded(InventoryType.RetainerCrystals))
        { pendingRetainerStock = null; return; }
        var retainer = RetainerManager.Instance()->GetActiveRetainer();
        var pages = RetainerPages.SelectMany(p => Rows(p.Dalamud)).ToList();
        if (retainer == null || pages.Count != retainer->ItemCount)
        {
            StockSkip(name, $"{pages.Count} occupied slots against the game's item count of {(retainer == null ? 0 : retainer->ItemCount)}");
            return;
        }
        var items = Totals(pages.Concat(Rows(GameInventoryType.RetainerCrystals)));
        var signature = string.Join(";", items.OrderBy(i => i.ItemId).ThenBy(i => i.Hq).Select(i => $"{i.ItemId}:{i.Hq}:{i.Quantity}"));
        if (pendingRetainerStock != (retainerId, signature)) { pendingRetainerStock = (retainerId, signature); return; }
        Stock.Record(new(characterId, StockSnapshot.Retainer, retainerId, name, DateTimeOffset.UtcNow, items));
        // Once per retainer per session, so a run's log shows each retainer was read without repeating every second.
        if (stockLogged.Add(retainerId) || lastStockSkip != null)
            plugin.Decisions.Record("Stock", "Retainer read", $"{pages.Count} occupied slots, {items.Length} item/quality " +
                "totals including crystals. Counts towards keep-in-stock entries.", retainer: name);
        lastStockSkip = null;
    }

    private void StockSkip(string retainer, string why)
    {
        pendingRetainerStock = null;
        var key = retainer + why;
        if (lastStockSkip == key) return;
        lastStockSkip = key;
        plugin.Decisions.Record("Stock", "Retainer not read", why + "; nothing recorded.", retainer: retainer);
    }

    private unsafe void Capture()
    {
        var rows = new List<InventoryRow>();
        foreach (var type in new[] { GameInventoryType.Inventory1, GameInventoryType.Inventory2,
                     GameInventoryType.Inventory3, GameInventoryType.Inventory4 })
            foreach (var item in Plugin.GameInventory.GetInventoryItems(type))
                if (!item.IsEmpty && item.Quantity > 0 && plugin.Items.Get(item.BaseItemId) is { } info)
                    rows.Add(new(info.Id, info.Name, item.IsHq, item.Quantity, type.ToString(), item.InventorySlot));
        Inventory = rows.ToArray();
        Crystals = Rows(GameInventoryType.Crystals).ToArray();
        Armoury = ArmouryTabs.SelectMany(Rows).ToArray();
        InventoryReadAt = DateTimeOffset.UtcNow;
        CaptureSaddlebag();

        var manager = RetainerManager.Instance();
        if (manager != null && manager->IsReady) ReadRoster(manager);
        var agent = AgentRetainer.Instance();
        var inventory = InventoryManager.Instance();
        if (manager == null || !manager->IsReady || agent == null || !agent->IsAgentActive() || inventory == null)
        { activeRetainer = 0; pendingRetainerStock = null; return; }
        var retainer = manager->GetActiveRetainer();
        if (retainer == null || retainer->RetainerId == 0) { activeRetainer = 0; pendingRetainerStock = null; return; }
        // Let a retainer switch settle before accepting its market container.
        if (activeRetainer != retainer->RetainerId) { activeRetainer = retainer->RetainerId; pendingRetainerStock = null; return; }
        CaptureRetainerStock(retainer->RetainerId, retainer->NameString);
        var container = inventory->GetInventoryContainer(InventoryType.RetainerMarket);
        if (container == null || !container->IsLoaded || container->Size != 20) return;
        var now = DateTimeOffset.UtcNow;
        var name = retainer->NameString;
        var listings = new List<RetainerListing>();
        retainers.TryGetValue(activeRetainer, out var previous);
        foreach (var item in Plugin.GameInventory.GetInventoryItems(GameInventoryType.RetainerMarket))
        {
            if (item.IsEmpty || item.Quantity <= 0) continue;
            if (item.InventorySlot >= 20) return;
            var price = inventory->GetRetainerMarketPrice((short)item.InventorySlot);
            if (price == 0 || plugin.Items.Get(item.BaseItemId) is not { } info)
            { CaptureSkip = $"slot {item.InventorySlot} has {(price == 0 ? "no price yet" : "an unknown item")}"; return; }
            var old = previous?.Listings.FirstOrDefault(l => l.Slot == item.InventorySlot && l.ItemId == info.Id &&
                l.Hq == item.IsHq && l.Quantity == item.Quantity && l.UnitPrice == price);
            listings.Add(new(info.Id, info.Name, item.IsHq, item.Quantity, price, activeRetainer, name,
                item.InventorySlot, old?.FirstSeen ?? now, now));
        }
        // Occupied, priced slots of the loaded container are the truth for the active retainer; the native count lags.
        CaptureSkip = null;
        retainers[activeRetainer] = new(characterId, activeRetainer, name, world, now, listings.ToArray(), retainer->MarketItemCount);
        // Keep actionable session captures flowing during transactions, but do not diff an intermediate price
        // dialog/container state. The confirmed stamp is written before the next display snapshot is accepted.
        var changing = plugin.Selling.ChangingListing || SellingGame.Visible("RetainerSell");
        foreach (var operation in inventory->PendingOperations) if (!operation.IsEmpty) changing = true;
        if (!changing)
        {
            var saved = Roster.For(characterId).FirstOrDefault(r => r.RetainerId == activeRetainer);
            if (saved?.ListingsObservedAt is { } since)
                foreach (var listing in saved.Listings)
                    if (plugin.Configuration.ListingStamps.TryGetValue($"{activeRetainer}:{listing.Slot}", out var stamp) &&
                        stamp.At > since && stamp.ItemId == listing.ItemId && stamp.Hq == listing.Hq)
                        Roster.ExcludeFromInference(characterId, activeRetainer, listing.Slot);
            var result = Roster.UpdateListings(retainers[activeRetainer], retainer->Gil, (byte)retainer->Town);
            foreach (var sale in result.Sales)
            {
                History.Add(sale);
                plugin.Decisions.Record("Sale", "Inferred", $"Vanished listing reconciled: {sale.Quantity} units, {sale.NetTotal:N0} gil after fees; time is detection.", sale.Name, name);
            }
            if (result.Unreconciled is { } reason) plugin.Decisions.Record("Sale", "Unreconciled", reason, retainer: name);
            if (result.Sales.Length > 0) Roster.Save();
        }
        plugin.Discovery.Observe(retainers[activeRetainer]);
        Status = $"Captured {name}: {listings.Count}/20 listings at {now.ToLocalTime():HH:mm:ss}. " +
            $"{retainers.Count} retainers observed this session.";
    }

    /// <summary>Applies the retention setting once it has settled, and ages old sales out hourly while the game runs.</summary>
    private void KeepHistoryWithinSetting()
    {
        var now = DateTimeOffset.UtcNow;
        var days = Math.Max(0, plugin.Configuration.SaleHistoryDays);
        if (days != historyDays) { historyDays = days; historyDaysSince = now; return; }
        if (days != History.KeepDays && now - historyDaysSince >= HistorySettle)
        {
            History.KeepDays = days;
            plugin.Decisions.Record("Sale history", "Keep period", days == 0 ? "Keeping every sale." : $"Keeping {days:N0} days.");
            TrimHistory();
        }
        else if (now >= nextHistoryTrim) TrimHistory();
    }

    private void TrimHistory()
    {
        nextHistoryTrim = DateTimeOffset.UtcNow.AddHours(1);
        var removed = History.Prune(DateTimeOffset.UtcNow);
        if (removed > 0)
            plugin.Decisions.Record("Sale history", "Trimmed", $"Removed {removed:N0} sale(s) older than {History.KeepDays:N0} " +
                "days, as set in Settings > Selling > Keep sale history.");
    }

    public void ComparePrices()
    {
        if (Comparing || plugin.Halt.IsHalted) return;
        if (world.Length == 0) { ComparisonStatus = "Log in to compare prices."; return; }
        var keys = retainers.Values.SelectMany(r => r.Listings).Select(l => (l.ItemId, l.Hq)).Distinct().ToArray();
        if (keys.Length == 0) { ComparisonStatus = "Visit a retainer with listings first."; return; }
        comparisonCancellation = CancellationTokenSource.CreateLinkedTokenSource(plugin.Halt.Token);
        comparisonCharacterId = characterId;
        ComparisonStatus = $"Checking {keys.Length} item/quality pairs…";
        comparison = CompareAsync(keys, world, comparisonCancellation.Token);
    }

    private async Task<Dictionary<(uint, bool), MarketSnapshot>> CompareAsync((uint Id, bool Hq)[] keys, string home,
        CancellationToken token)
    {
        var results = new Dictionary<(uint, bool), MarketSnapshot>();
        foreach (var key in keys)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            results[key] = await pricing.GetMarketAsync(key.Id, key.Hq, 20, deadline.Token, home).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return results;
    }

    public void Dispose()
    {
        Plugin.ChatGui.LogMessage -= OnLogMessage;
        Plugin.MarketBoard.TaxRatesReceived -= OnTaxRates;
        SaveNotices();
        if (Roster.Dirty) Roster.Save();
        if (Stock.Dirty) Stock.Save(); // up to ten seconds of readings used to be lost on unload (D-130)
        comparisonCancellation?.Cancel();
        var cancellation = comparisonCancellation;
        // Observe a pending cancellation/failure without running game code after unload.
        if (comparison != null) _ = comparison.ContinueWith(t => { _ = t.Exception; cancellation?.Dispose(); }, TaskScheduler.Default);
        else cancellation?.Dispose();
        History.Save();
    }
}
