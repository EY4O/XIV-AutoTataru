using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MarketPilot.Core.Game;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Game;

public sealed record SellingState(ulong RetainerId, string Name, StockSlot[] Stock,
    RetainerListing[] Current, RetainerListing[] All, HashSet<string> OwnNames);

/// <summary>Native calls are isolated here. All pointers are reacquired on the framework thread.</summary>
public sealed unsafe class SellingGame(Plugin plugin)
{
    public bool InventoryBusy()
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null) return true;
        foreach (var operation in inventory->PendingOperations) if (!operation.IsEmpty) return true;
        return false;
    }

    public SellingState Read()
    {
        if (plugin.CurrentCharacter == null || !Worlds.AtHome)
            throw new InvalidOperationException("Selling works on your home world only, where your retainers are.");
        var manager = RetainerManager.Instance();
        var inventory = InventoryManager.Instance();
        var agent = AgentRetainer.Instance();
        if (manager == null || !manager->IsReady)
            throw new InvalidOperationException("Retainer manager is not ready.");
        if (inventory == null) throw new InvalidOperationException("Inventory manager is unavailable.");
        if (agent == null || !agent->IsAgentActive())
            throw new InvalidOperationException("Retainer agent is inactive; open the chosen retainer first.");
        // The agent's associated addon is not a reliable readiness check for the selling window.
        var sellingWindow = Plugin.GameGui.GetAddonByName<AtkUnitBase>("RetainerSellList");
        if (sellingWindow == null || !sellingWindow->IsVisible || !sellingWindow->IsReady)
            throw new InvalidOperationException("Retainer selling window is not visible and ready.");
        var retainer = manager->GetActiveRetainer();
        if (retainer == null || retainer->RetainerId == 0) throw new InvalidOperationException("No active retainer.");
        if (!retainer->Available) throw new InvalidOperationException("Active retainer is unavailable.");
        var sellDialog = Plugin.GameGui.GetAddonByName<AddonRetainerSell>("RetainerSell");
        if (sellDialog != null && sellDialog->IsVisible) throw new InvalidOperationException("Close the manual listing dialog before running.");
        var market = inventory->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null || !market->IsLoaded || market->Size != 20) throw new InvalidOperationException("Retainer market is not loaded.");
        var now = DateTimeOffset.UtcNow;
        var observed = plugin.Observations.Retainers.FirstOrDefault(r => r.RetainerId == retainer->RetainerId);
        if (observed == null || now - observed.CapturedAt > TimeSpan.FromSeconds(3))
            throw new ListingsSettlingException($"Active retainer snapshot is {(observed == null ? "missing" : $"{(now - observed.CapturedAt).TotalSeconds:0} s old")}; " +
                $"native listing count {retainer->MarketItemCount}; last capture skip: {plugin.Observations.CaptureSkip ?? "none"}.");
        var current = new List<RetainerListing>();
        for (var index = 0; index < 20; index++)
        {
            var item = market->GetInventorySlot(index);
            if (item == null) throw new InvalidOperationException("Missing market slot.");
            if (item->GetBaseItemId() == 0 || item->GetQuantity() == 0) continue;
            var id = item->GetBaseItemId(); var hq = (item->GetFlags() & InventoryItem.ItemFlags.HighQuality) != 0;
            var quantity = checked((int)item->GetQuantity());
            var price = inventory->GetRetainerMarketPrice((short)index);
            if (price is 0 or > 999_999_999) throw new InvalidOperationException("Invalid listing price.");
            // FirstSeen gates repricing: the time of our own confirmed action on exactly this listing, else "long ago"
            // so listings we did not set (or unknown after a reload) are eligible at once (D-041).
            plugin.Configuration.ListingStamps.TryGetValue($"{retainer->RetainerId}:{index}", out var stamp);
            var since = stamp != null && stamp.ItemId == id && stamp.Hq == hq && stamp.Quantity == quantity && stamp.Price == price
                ? stamp.At : DateTimeOffset.UnixEpoch;
            current.Add(new(id, plugin.Items.Get(id)?.Name ?? $"#{id}", hq, quantity, price,
                retainer->RetainerId, retainer->NameString, (uint)index, since, now));
        }
        var all = new List<RetainerListing>(current);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var own in manager->Retainers)
        {
            if (own.RetainerId == 0) continue;
            if (string.IsNullOrWhiteSpace(own.NameString)) throw new InvalidOperationException("Retainer roster incomplete.");
            names.Add(own.NameString);
            // Keep every owned name for competitor filtering, but inactive retainers cannot sell.
            if (!own.Available) continue;
            if (own.RetainerId == retainer->RetainerId) continue;
            var snapshot = plugin.Observations.Retainers.FirstOrDefault(r => r.RetainerId == own.RetainerId);
            // A native count of 0 is only trusted when we hold no snapshot: it lags after our own listings, so a
            // snapshot with listings must still count toward caps and own-price protection.
            if (snapshot == null && own.MarketItemCount == 0) continue;
            var maxAge = plugin.Settings.Selling.SnapshotMaxAge;
            if (snapshot == null || now - snapshot.CapturedAt > maxAge || !snapshot.Matches(own.MarketItemCount))
                throw new InvalidOperationException($"Visit {own.NameString} to refresh its listings first ({maxAge.TotalMinutes:0}-minute limit).");
            all.AddRange(snapshot.Listings);
        }
        if (names.Count != manager->GetRetainerCount()) throw new InvalidOperationException("Retainer roster incomplete.");
        var stock = new List<StockSlot>();
        foreach (var type in new[] { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 })
        {
            var container = inventory->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded || container->Size != 35) throw new InvalidOperationException("Main bags not fully loaded.");
            for (var slot = 0; slot < container->Size; slot++)
            {
                var item = container->GetInventorySlot(slot);
                if (item == null || item->GetBaseItemId() == 0 || item->GetQuantity() == 0) continue;
                if (Blocked(item) != null || plugin.Items.Get(item->GetBaseItemId()) is not { IsMarketable: true }) continue;
                stock.Add(new((int)type, slot, item->GetBaseItemId(), (item->GetFlags() & InventoryItem.ItemFlags.HighQuality) != 0, checked((int)item->GetQuantity())));
            }
        }
        return new(retainer->RetainerId, retainer->NameString, stock.ToArray(), current.ToArray(), all.ToArray(), names);
    }

    /// <summary>Why this piece cannot be listed, or null when it can.</summary>
    private static PassReason? Blocked(InventoryItem* item)
    {
        var flags = item->GetFlags();
        if ((flags & InventoryItem.ItemFlags.Collectable) != 0) return PassReason.Collectable; // its number is not spiritbond
        if (item->GetSpiritbondOrCollectability() != 0) return PassReason.Worn;
        // A melded piece would go out at the plain item's price and take its materia with it (D-130).
        if (item->GetMateriaCount() > 0) return PassReason.Materia;
        return (flags & InventoryItem.ItemFlags.CompanyCrestApplied) != 0 ? PassReason.Crest : null;
    }

    /// <summary>
    /// Held pieces that a run passes over, with the reason (D-135): in the main bags but not fit to list, worn right now, or
    /// in the Armoury Chest. For the log only, so a container that is not loaded is left out instead of stopping the run.
    /// </summary>
    public IReadOnlyList<(uint ItemId, bool Hq, PassReason Reason)> PassedOverPieces()
    {
        var found = new List<(uint, bool, PassReason)>();
        var inventory = InventoryManager.Instance();
        if (inventory == null) return found;
        void Look(InventoryType type, PassReason? always)
        {
            var container = inventory->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded) return;
            for (var slot = 0; slot < container->Size; slot++)
            {
                var item = container->GetInventorySlot(slot);
                if (item == null || item->GetBaseItemId() == 0 || item->GetQuantity() == 0) continue;
                if ((always ?? Blocked(item)) is { } reason)
                    found.Add((item->GetBaseItemId(), (item->GetFlags() & InventoryItem.ItemFlags.HighQuality) != 0, reason));
            }
        }
        foreach (var type in new[] { InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4 })
            Look(type, null);
        Look(InventoryType.EquippedItems, PassReason.Wearing);
        foreach (var type in BuyingGame.Armoury) Look(type, PassReason.ArmouryChest);
        return found;
    }

    // 19:09 live log: InventoryManager.MoveToRetainerMarket only moved the item client-side; MarketItemCount stayed 0
    // and the listing vanished on reopen. Listing now uses the game's own Put Up for Sale dialog (D-034).

    /// <summary>Opens the normal pricing dialog for the planned source slot. False while pacing blocks.</summary>
    public bool OpenListingDialog(SellAction action, SellingState state)
    {
        if (InventoryBusy()) throw new InvalidOperationException("An inventory operation is already pending.");
        if (action.Reprice)
        {
            if (!state.Current.Any(l => l.Slot == action.MarketSlot && l.ItemId == action.Item.ItemId && l.Hq == action.Hq &&
                l.Quantity == action.Quantity && l.UnitPrice == action.PreviousPrice))
                throw new InvalidOperationException("Listing changed before repricing.");
        }
        else if (!state.Stock.Any(s => s.Container == action.Container && s.Slot == action.SourceSlot &&
            s.ItemId == action.Item.ItemId && s.Hq == action.Hq && s.Quantity == action.SourceQuantity))
            throw new InvalidOperationException("Inventory changed before listing.");
        if (Visible("RetainerSell") || Visible("ItemSearchResult") || Visible("ItemHistory"))
            throw new InvalidOperationException("Close existing selling/comparison dialogs before listing.");
        var agent = AgentRetainer.Instance();
        if (agent == null || !agent->IsAgentActive()) throw new InvalidOperationException("Retainer agent is inactive.");
        if (!plugin.Pacing.TryAcquire(action.Reprice ? "Open price window for listing" : "Open listing dialog")) return false;
        // Installed InventoryContextEvent docs: AgentRetainer Put Up for Sale = 2. On a RetainerMarket slot it opens the
        // listing's own price window prefilled with its quantity and price (00:17 probe, D-039).
        if (action.Reprice) agent->HandleCallback((uint)action.MarketSlot, InventoryType.RetainerMarket, 0, 2);
        else agent->HandleCallback((uint)action.SourceSlot, (InventoryType)action.Container, 0, 2);
        return true;
    }

    /// <summary>
    /// Sets quantity and price in the open dialog and verifies the dialog's own item name and total.
    /// Null while the dialog is not ready; true once values are set and verified.
    /// </summary>
    public bool? FillListingDialog(SellAction action, ref bool valuesSet)
    {
        var dialog = Plugin.GameGui.GetAddonByName<AddonRetainerSell>("RetainerSell");
        if (dialog == null || !dialog->IsVisible || !dialog->IsReady) return null;
        // 03:10/03:13 live (D-116): the comparison can open by itself with every price window, from a game or plugin
        // option outside AutoTataru (the compare step already allowed for it). This item's is closed before anything
        // is confirmed; the values are verified after it closes. Another item's comparison still stops the run.
        if (Visible("ItemSearchResult") || Visible("ItemHistory"))
        {
            CloseOwnComparison(action);
            return null;
        }
        if (dialog->ItemName == null || dialog->Quantity == null || dialog->AskingPrice == null || dialog->Total == null)
            throw new InvalidOperationException("Unexpected listing dialog layout.");
        var shown = dialog->ItemName->NodeText.ToString();
        if (!shown.Contains(action.Item.ItemName, StringComparison.Ordinal))
            throw new InvalidOperationException($"Listing dialog shows '{shown}', expected {action.Item.ItemName}. Close it and restart.");
        if (!valuesSet)
        {
            // A reprice keeps the listing's quantity: require the prefilled values and never write the quantity.
            if (action.Reprice && (dialog->Quantity->Value != action.Quantity || dialog->AskingPrice->Value != action.PreviousPrice))
                throw new InvalidOperationException($"Price window shows {dialog->Quantity->Value} x {dialog->AskingPrice->Value}, expected the listing's " +
                    $"{action.Quantity} x {action.PreviousPrice}. Cancel it; nothing was submitted.");
            // triggerCallback=true mirrors user input so the dialog updates its own total.
            if (!action.Reprice) dialog->Quantity->InnerSetValue(action.Quantity, true, false);
            dialog->AskingPrice->InnerSetValue(checked((int)action.Price), true, false);
            valuesSet = true;
            return null; // Verify on the next frame, after the dialog has processed the values.
        }
        if (dialog->Quantity->Value != action.Quantity || dialog->AskingPrice->Value != action.Price)
            throw new InvalidOperationException($"Listing dialog holds {dialog->Quantity->Value} × {dialog->AskingPrice->Value}, " +
                $"expected {action.Quantity} × {action.Price}. Close it; nothing was submitted.");
        var total = new string(dialog->Total->NodeText.ToString().Where(char.IsDigit).ToArray());
        var expected = ((long)action.Quantity * action.Price).ToString();
        if (total != expected)
            throw new InvalidOperationException($"Listing dialog total '{dialog->Total->NodeText}' does not equal {expected}. Close it; nothing was submitted.");
        return true;
    }

    /// <summary>
    /// Clicks the dialog's Confirm button, after checking once more that it holds this action's quantity and price.
    /// False while pacing blocks or while an auto-opened comparison is still being closed (D-116).
    /// </summary>
    public bool ConfirmListingDialog(SellAction action)
    {
        var dialog = Plugin.GameGui.GetAddonByName<AddonRetainerSell>("RetainerSell");
        if (dialog == null || !dialog->IsVisible || !dialog->IsReady) throw new InvalidOperationException("Listing dialog closed before confirmation.");
        if (Visible("ItemSearchResult") || Visible("ItemHistory"))
        {
            CloseOwnComparison(action);
            return false;
        }
        if (dialog->Quantity == null || dialog->AskingPrice == null ||
            dialog->Quantity->Value != action.Quantity || dialog->AskingPrice->Value != action.Price)
            throw new InvalidOperationException($"Listing dialog changed before Confirm; expected {action.Quantity} × {action.Price}. " +
                "Close it; nothing was submitted.");
        if (dialog->Confirm == null || !dialog->Confirm->IsEnabled) throw new InvalidOperationException("Listing dialog Confirm is unavailable.");
        return NativeUi.Click(plugin, dialog->Confirm, "Confirm listing");
    }

    private ulong comparisonNotedFor;

    /// <summary>
    /// Closes a comparison that opened with the price window, one window per paced step, history first (as the compare
    /// step does). It must be this item's: another item's comparison means the state is not what the plan assumed.
    /// </summary>
    private void CloseOwnComparison(SellAction action)
    {
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy == null || proxy->SearchItemId != action.Item.ItemId)
            throw new InvalidOperationException("Another item's price comparison opened with the listing dialog. Close the dialogs and restart.");
        var name = Visible("ItemHistory") ? "ItemHistory" : "ItemSearchResult";
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(name);
        if (addon == null || !addon->IsReady || !plugin.Pacing.TryAcquire("Close " + name)) return;
        if (!addon->Close(true)) throw new InvalidOperationException($"Could not close {name}. Close the dialogs and restart.");
        // Once per listing, so the log says why the step took a moment longer.
        var key = ((ulong)action.MarketSlot << 32) | action.Item.ItemId;
        if (comparisonNotedFor == key) return;
        comparisonNotedFor = key;
        plugin.Decisions.Record("Sell", "Closed comparison", "The price comparison opened by itself with the price " +
            "window (a game or plugin option); closed it before setting and confirming the price.", action.Item.ItemName);
    }

    public static bool Visible(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(name);
        return addon != null && addon->IsVisible;
    }
}

/// <summary>Native listing slots and the retainer's listing count disagree; seen live just after a listing.</summary>
/// Also the 19:04 case: the snapshot stayed older than 3 s after a listing (a new slot unpriced or count lagging).
public sealed class ListingsSettlingException(string detail) : InvalidOperationException("Retainer listings are still updating: " + detail);
