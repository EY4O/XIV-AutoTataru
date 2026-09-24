using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Network.Structures;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Game;

/// <summary>One normal selling-dialog comparison at a time; never confirms a sale.</summary>
public sealed unsafe class LiveSellingMarket : IDisposable
{
    private readonly Plugin plugin;
    private readonly ConcurrentQueue<(uint Item, MarketSale[] Sales)> history = new();
    private readonly ConcurrentQueue<(int Request, uint Item, ulong Listing, OfferRow Row)> offerings = new();
    private readonly HashSet<(int Request, uint Item, ulong Listing)> receivedListings = [];
    private readonly Dictionary<(int Request, uint Item, ulong Listing), OfferRow> receivedRows = [];
    /// <summary>Copied Dalamud-parsed listing values; event objects are never retained.</summary>
    private readonly record struct OfferRow(uint Price, uint Quantity, bool Hq, bool Mannequin, ulong RetainerId);
    private int stage;
    private uint itemId;
    private bool hq;
    private ulong retainerId;
    private InventoryType container;
    private int slot;
    private uint quantity;
    private MarketSale[]? sales;
    private LiveMarketQuote? result;
    private DateTimeOffset requestedAt;
    private DateTimeOffset historyClickedAt = DateTimeOffset.MaxValue;
    private volatile bool acceptingHistory;
    private bool pendingReported;
    private string? lastWait;
    public LiveSellingMarket(Plugin plugin)
    {
        this.plugin = plugin;
        Plugin.MarketBoard.HistoryReceived += OnHistory;
        Plugin.MarketBoard.OfferingsReceived += OnOfferings;
    }

    private void OnOfferings(IMarketBoardCurrentOfferings response)
    {
        if (!acceptingHistory) return;
        foreach (var row in response.ItemListings)
            offerings.Enqueue((response.RequestId, row.ItemId, row.ListingId,
                new(row.PricePerUnit, row.ItemQuantity, row.IsHq, row.OnMannequin, row.RetainerId)));
    }

    private void OnHistory(IMarketBoardHistory response)
    {
        if (!acceptingHistory) return;
        // Copy event data immediately. Never retain game-owned/event-owned objects.
        var rows = response.HistoryListings.Where(r => !r.OnMannequin && r.SalePrice is > 0 and <= 999_999_999 &&
            r.Quantity is > 0 and <= int.MaxValue).Select(r => new MarketSale((int)r.SalePrice,
                (int)r.Quantity, r.IsHq, new DateTimeOffset(r.PurchaseTime.ToUniversalTime()).ToUnixTimeSeconds())).ToArray();
        history.Enqueue((response.ItemId, rows));
    }

    public void Reset()
    {
        acceptingHistory = false; history.Clear(); offerings.Clear(); receivedListings.Clear(); receivedRows.Clear();
        stage = 0; itemId = 0; sales = null; historyClickedAt = DateTimeOffset.MaxValue; result = null; pendingReported = false; lastWait = null;
    }
    private static bool Visible(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(name);
        return addon != null && addon->IsVisible;
    }
    public void Begin(uint id, bool quality, SellingState state)
    {
        Reset();
        if (Visible("RetainerSell") || Visible("ItemSearchResult") || Visible("ItemHistory"))
            throw new InvalidOperationException("Close existing selling/comparison dialogs before a live comparison.");
        itemId = id; hq = quality; retainerId = state.RetainerId;
        var stock = state.Stock.FirstOrDefault(s => s.ItemId == id && s.Hq == quality);
        var listed = state.Current.FirstOrDefault(l => l.ItemId == id && l.Hq == quality);
        if (stock != null) { container = (InventoryType)stock.Container; slot = stock.Slot; quantity = (uint)stock.Quantity; }
        else if (listed != null) { container = InventoryType.RetainerMarket; slot = (int)listed.Slot; quantity = (uint)listed.Quantity; }
        else throw new InvalidOperationException("No matching inventory or listed item to compare.");
    }

    private void Guard()
    {
        var manager = RetainerManager.Instance();
        if (!Worlds.AtHome) throw new InvalidOperationException("World changed during live comparison.");
        if (plugin.Halt.IsHalted || manager == null || !manager->IsReady || manager->GetActiveRetainer() == null ||
            manager->GetActiveRetainer()->RetainerId != retainerId || !manager->GetActiveRetainer()->Available)
            throw new InvalidOperationException("Retainer changed during live comparison.");
        var inventory = InventoryManager.Instance();
        var bag = inventory == null ? null : inventory->GetInventoryContainer(container);
        var item = bag == null || !bag->IsLoaded || slot < 0 || slot >= bag->Size ? null : bag->GetInventorySlot(slot);
        if (item == null || item->GetBaseItemId() != itemId || item->GetQuantity() != quantity ||
            ((item->GetFlags() & InventoryItem.ItemFlags.HighQuality) != 0) != hq)
            throw new InvalidOperationException("Comparison source slot changed.");
    }

    private bool Click(AtkComponentButton* button, string action, Action? beforeClick = null) =>
        NativeUi.Click(plugin, button, action, beforeClick);

    private bool Close(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(name);
        if (addon == null || !addon->IsVisible) return true;
        if (!addon->IsReady || !plugin.Pacing.TryAcquire("Close " + name)) return false;
        if (!addon->Close(true)) throw new InvalidOperationException("Could not close " + name);
        stage++; // Dedicated wait stage prevents repeated closes.
        return false;
    }

    private static List<string> VisibleAddons()
    {
        var names = new List<string>();
        var stage = AtkStage.Instance();
        if (stage == null || stage->RaptureAtkUnitManager == null) return names;
        var list = &stage->RaptureAtkUnitManager->AtkUnitManager.AllLoadedUnitsList;
        for (var i = 0; i < list->Count && i < list->Entries.Length; i++)
        {
            var unit = list->Entries[i].Value;
            if (unit != null && unit->IsVisible) names.Add(unit->NameString);
        }
        return names;
    }

    private LiveMarketQuote? WaitFor(string reason)
    {
        if (lastWait != reason) { lastWait = reason; plugin.Decisions.Record("Compare", "Waiting", reason); }
        return null;
    }

    private void Drain()
    {
        while (history.TryDequeue(out var received)) if (received.Item == itemId) sales = received.Sales;
        while (offerings.TryDequeue(out var received))
        {
            var key = (received.Request, received.Item, received.Listing);
            receivedListings.Add(key); receivedRows[key] = received.Row;
        }
    }

    // Live 16:49 log: WaitingForListings stayed set after all 100 rows arrived. Treat a nonempty
    // native list as complete only when every row matches a captured response for this request.
    // Empty results still require the native flag to clear.
    private bool Corroborated(InfoProxyItemSearch* proxy)
    {
        if (sales == null || proxy->ListingCount == 0 || proxy->ListingCount > proxy->Listings.Length) return false;
        for (var i = 0; i < proxy->ListingCount; i++)
        {
            var row = proxy->Listings[i];
            if (row.ItemId != itemId || !receivedListings.Contains((proxy->CurrentRequestId, itemId, row.ListingId))) return false;
        }
        return true;
    }

    public LiveMarketQuote? Poll()
    {
        Guard();
        if (stage == 0)
        {
            var agent = AgentRetainer.Instance();
            if (agent == null || !agent->IsAgentActive()) throw new InvalidOperationException("Retainer agent is inactive.");
            if (!plugin.Pacing.TryAcquire("Open item pricing dialog")) return null;
            // Opening the dialog can trigger automatic comparison UI. Capture before that happens.
            requestedAt = DateTimeOffset.UtcNow;
            acceptingHistory = true;
            // Installed InventoryContextEvent docs: AgentRetainer Put Up for Sale = 2.
            agent->HandleCallback((uint)slot, container, 0, 2);
            stage = 1;
        }
        else if (stage == 1)
        {
            var dialog = Plugin.GameGui.GetAddonByName<AddonRetainerSell>("RetainerSell");
            if (dialog == null || !dialog->IsReady || !dialog->IsVisible) return null;
            var proxy = InfoProxyItemSearch.Instance();
            if (proxy == null) throw new InvalidOperationException("Market comparison service is unavailable.");
            if (Visible("ItemSearchResult") || Visible("ItemHistory"))
            {
                if (proxy->SearchItemId != itemId) throw new InvalidOperationException("Another item's comparison opened during this run.");
                plugin.Decisions.Record("Compare", "Waiting for matching results", "Comparison UI opened with the pricing dialog; fresh history and listing responses are still required.");
                stage = Visible("ItemHistory") ? 3 : 2;
                return null;
            }
            // Live 16:49/18:49 logs: WaitingForListings can stay set with no request in flight, so it cannot gate
            // this click. The native button's enabled state does; fresh response identities are still required.
            if (proxy->WaitingForListings && !pendingReported)
            {
                plugin.Decisions.Record("Compare", "Note", "Native pending flag is set before Compare Prices; relying on the button's enabled state.");
                pendingReported = true;
            }
            if (dialog->ComparePrices == null) return WaitFor("Compare Prices button is absent.");
            if (!dialog->ComparePrices->IsEnabled) return WaitFor("Compare Prices button is disabled.");
            if (!Click(dialog->ComparePrices, "Compare live prices", () =>
                { history.Clear(); offerings.Clear(); receivedListings.Clear(); receivedRows.Clear(); requestedAt = DateTimeOffset.UtcNow; acceptingHistory = true; })) return null;
            stage = 2;
        }
        else if (stage == 2)
        {
            if (Visible("ItemHistory")) { stage = 3; historyClickedAt = DateTimeOffset.UtcNow; return null; }
            var addon = Plugin.GameGui.GetAddonByName<AddonItemSearchResult>("ItemSearchResult");
            if (addon == null) return WaitFor("Comparison results addon is absent.");
            if (!addon->IsVisible) return WaitFor("Comparison results addon is hidden.");
            if (!addon->IsReady) return WaitFor("Comparison results addon has not completed setup.");
            var proxy = InfoProxyItemSearch.Instance();
            if (proxy == null || proxy->SearchItemId != itemId) throw new InvalidOperationException("Comparison item changed.");
            Drain();
            if (proxy->WaitingForListings && !Corroborated(proxy))
                return WaitFor($"Before History: native listings request pending; item {itemId}, request {proxy->CurrentRequestId}, " +
                    $"native listings {proxy->ListingCount}, received listing rows {receivedListings.Count}, history {(sales == null ? "missing" : "received")}.");
            if (addon->History == null) return WaitFor("Comparison History button is absent.");
            if (!addon->History->IsEnabled) return WaitFor("Comparison History button is disabled.");
            if (addon->History->OwnerNode == null) return WaitFor("Comparison History button has no owner node.");
            if (Click(addon->History, "Open market sale history")) { stage = 3; historyClickedAt = DateTimeOffset.UtcNow; }
        }
        else if (stage == 3)
        {
            Drain();
            if (!Visible("ItemHistory"))
            {
                // 18:57 live log: the history window is ItemHistory (ItemSearchHistory.uld exists but is not this window).
                if (DateTimeOffset.UtcNow - historyClickedAt < TimeSpan.FromSeconds(10)) return WaitFor("History window is not visible yet.");
                throw new InvalidOperationException("ItemHistory not visible 10 s after History click. Visible Item/History windows: [" +
                    string.Join(", ", VisibleAddons().Where(n => n.Contains("Item") || n.Contains("History"))) + "]. Close them manually.");
            }
            if (sales == null) return WaitFor($"No fresh history response for item {itemId} yet.");
            var proxy = InfoProxyItemSearch.Instance();
            if (proxy == null || proxy->SearchItemId != itemId) throw new InvalidOperationException("Comparison item changed.");
            if (proxy->WaitingForListings && !Corroborated(proxy)) return WaitFor("Native listings request has not completed.");
            if (proxy->ListingCount > proxy->Listings.Length) throw new InvalidOperationException("Invalid comparison listing count.");
            var rows = new List<MarketListing>();
            int mannequin = 0, invalid = 0, nativeMannequin = 0, nativeSet = 0, nativeDiffers = 0;
            for (var i = 0; i < proxy->ListingCount; i++)
            {
                var row = proxy->Listings[i];
                if (row.ItemId != itemId) throw new InvalidOperationException("Stale comparison listing.");
                if (!receivedListings.Contains((proxy->CurrentRequestId, itemId, row.ListingId)))
                    return WaitFor($"Waiting for listing response identity: item {itemId}, native request {proxy->CurrentRequestId}; " +
                        $"received requests [{string.Join(",", receivedListings.Select(r => r.Request).Distinct())}].");
                // 19:28 live log: 9 native rows but only 3 kept, and the visible lowest ask was missing. Values now come
                // from Dalamud's parsed offering for the same request/listing ID; only mannequin rows are excluded.
                // IsSellingAsSet is documented only for set sales and is recorded for diagnosis, not used as a filter.
                var offer = receivedRows[(proxy->CurrentRequestId, itemId, row.ListingId)];
                if (row.IsMannequin) nativeMannequin++;
                if (row.IsSellingAsSet) nativeSet++;
                if (offer.Price != row.UnitPrice || offer.Quantity != row.Quantity) nativeDiffers++;
                if (offer.Mannequin) { mannequin++; continue; }
                if (offer.Price is 0 or > 999_999_999 || offer.Quantity is 0 or > int.MaxValue) { invalid++; continue; }
                rows.Add(new((int)offer.Price, (int)offer.Quantity, offer.Hq, offer.RetainerId == 0 ? null : offer.RetainerId.ToString()));
            }
            var own = new List<string>();
            foreach (var retainer in RetainerManager.Instance()->Retainers)
                if (retainer.RetainerId != 0) own.Add(retainer.RetainerId.ToString());
            result = new(itemId, hq, Worlds.CurrentName, requestedAt,
                rows.ToArray(), sales, own.ToArray());
            plugin.Decisions.Record("Compare", "Captured", $"Live item {itemId}: {rows.Count} of {proxy->ListingCount} listings kept " +
                $"(mannequin {mannequin}, invalid {invalid}; native flags: mannequin {nativeMannequin}, set {nativeSet}, value differs {nativeDiffers}) " +
                $"and {sales.Length} sales. Lowest asks: {string.Join(", ", rows.OrderBy(r => r.PricePerUnit).Take(8).Select(r =>
                    $"{r.PricePerUnit:N0}×{r.Quantity}{(r.Hq ? " HQ" : "")}{(own.Contains(r.RetainerID ?? "") ? " own" : "")}"))}.");
            acceptingHistory = false; stage = 4;
        }
        else if (stage == 4) { if (Close("ItemHistory")) stage = 6; }
        else if (stage == 5) { if (!Visible("ItemHistory")) stage = 6; }
        else if (stage == 6) { if (Close("ItemSearchResult")) stage = 8; }
        else if (stage == 7) { if (!Visible("ItemSearchResult")) stage = 8; }
        else if (stage == 8) { if (Close("RetainerSell")) stage = 10; }
        else if (stage == 9) { if (!Visible("RetainerSell")) stage = 10; }
        else if (stage == 10) return result;
        return null;
    }

    public void Dispose()
    {
        acceptingHistory = false;
        Plugin.MarketBoard.HistoryReceived -= OnHistory;
        Plugin.MarketBoard.OfferingsReceived -= OnOfferings;
    }
}
