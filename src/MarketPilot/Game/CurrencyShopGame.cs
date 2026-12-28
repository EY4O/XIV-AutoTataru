using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MarketPilot.Core.Shops;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Game;

/// <summary>The quantity field and the price text of one visible row of the exchange window.</summary>
public sealed record ExchangeRowState(int Quantity, int Min, int Max, ulong? Price);

/// <summary>The exchange question as the game shows it.</summary>
public sealed record ExchangeQuestionState(string Text, string Yes, string No, uint? ItemId, int? Quantity);

/// <summary>
/// The windows of an NPC's currency shop (M20c, D-128). Every window name, node id, value place and event used here
/// was seen in the owner's recordings of 2026-11-28 (D-127); nothing is a guessed callback (D-030). Rows are selected
/// with the list's own item events, as the market board and the retainer menu are (D-059).
/// </summary>
public sealed unsafe class CurrencyShopGame(Plugin plugin)
{
    public const string ShopWindow = "ShopExchangeCurrency", MenuWindow = "SelectIconString", QuestionWindow = "SelectYesno";

    /// <summary>Node ids of the recorded window: the row list, and in each item row the quantity field and the price text.</summary>
    private const uint ListNode = 20, QuantityNode = 5, PriceNode = 6;

    private bool closeSent;

    private static AtkUnitBase* Ready(string name)
    {
        var addon = Plugin.GameGui.GetAddonByName<AtkUnitBase>(name);
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    public bool ShopOpen => Ready(ShopWindow) != null;
    public bool MenuOpen => Ready(MenuWindow) != null;
    public bool QuestionOpen => Ready(QuestionWindow) != null;

    /// <summary>The shop window exists at all, ready or not: for knowing when it has really gone.</summary>
    public bool ShopLoaded => Plugin.GameGui.GetAddonByName<AtkUnitBase>(ShopWindow) != null;

    public void Reset() => closeSent = false;

    public bool InventoryBusy()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return true;
        foreach (var operation in manager->PendingOperations) if (!operation.IsEmpty) return true;
        return false;
    }

    /// <summary>
    /// Units in the bags and the Armoury Chest, not equipped ones. The recorder's bag count showed 0, 1 and 4 at the right
    /// moments (D-127); the Armoury Chest is counted since D-130, because the game may put bought gear there.
    /// </summary>
    public long Count(uint itemId, bool hq)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) throw new InvalidOperationException("Inventory unavailable.");
        return manager->GetInventoryItemCount(itemId, hq, false, true, 0);
    }

    /// <summary>
    /// Selects the NPC's menu row whose text is the shop's name. The game data and the menu are texts of the same
    /// client, so this needs no English. Returns true when the selection was sent.
    /// </summary>
    public bool SelectShop(string shopName)
    {
        var addon = (AddonSelectIconString*)Ready(MenuWindow);
        if (addon == null) return false;
        var menu = &addon->PopupMenu.PopupMenu;
        if (menu->List == null || menu->EntryNames == null || menu->EntryCount is < 1 or > 32)
            throw new InvalidOperationException("The NPC's menu is laid out differently from the recorded one.");
        var wanted = BuyingGame.Sanitize(shopName).Trim();
        var names = new List<string>();
        for (var i = 0; i < menu->EntryCount; i++) names.Add(BuyingGame.Sanitize(menu->EntryNames[i].ToString()).Trim());
        var matches = Enumerable.Range(0, names.Count).Where(i => string.Equals(names[i], wanted, StringComparison.Ordinal)).ToList();
        if (matches.Count != 1)
            throw new InvalidOperationException($"The NPC's menu has {matches.Count} rows named \"{wanted}\". " +
                $"Rows: {string.Join(" | ", names)}. Nothing was selected.");
        if (menu->List->GetItemDisabledState(matches[0]))
            throw new InvalidOperationException($"\"{wanted}\" cannot be selected in the NPC's menu.");
        if (!plugin.Pacing.TryAcquire("NPC menu: " + wanted)) return false;
        menu->List->DispatchItemEvent(matches[0], AtkEventType.ListItemClick);
        return true;
    }

    /// <summary>The rows of the open shop window and the currency it says the player holds.</summary>
    public IReadOnlyList<ExchangeRow> Rows(out uint held)
    {
        var addon = Ready(ShopWindow);
        if (addon == null) throw new InvalidOperationException("The shop window is not open.");
        if (addon->AtkValues == null || addon->AtkValuesCount < ExchangeWindow.ValuesNeeded)
            throw new InvalidOperationException($"The shop window has {addon->AtkValuesCount} values; the recorded window had " +
                $"at least {ExchangeWindow.ValuesNeeded}. It is another window, or a game patch changed it.");
        var values = new uint?[ExchangeWindow.ValuesNeeded];
        for (var i = 0; i < values.Length; i++)
        {
            var value = &addon->AtkValues[i];
            values[i] = (value->Type & AtkValueType.TypeMask) == AtkValueType.UInt ? value->UInt : null;
        }
        var (rows, problem) = ExchangeWindow.Read(i => i >= 0 && i < values.Length ? values[i] : null);
        if (rows == null) throw new InvalidOperationException(problem + " Nothing was selected.");
        held = values[ExchangeWindow.Held] ?? throw new InvalidOperationException("The shop window does not state the held currency.");
        return rows;
    }

    private static AtkComponentTreeList* List()
    {
        var addon = Ready(ShopWindow);
        if (addon == null) throw new InvalidOperationException("The shop window is not open.");
        var node = addon->GetNodeById(ListNode);
        var list = node == null ? null : node->GetAsAtkComponentTreeList();
        if (list == null) throw new InvalidOperationException("The shop window has no row list where the recorded window had one.");
        return list;
    }

    /// <summary>
    /// The quantity field and price of a row, or null while the row is scrolled out of view: the window only builds
    /// the rows it shows.
    /// </summary>
    public ExchangeRowState? Row(int row)
    {
        var numeric = Quantity(row, out var component);
        if (numeric == null) return null;
        var price = component->GetTextNodeById(PriceNode);
        ulong? shown = null;
        if (price != null)
        {
            var numbers = PurchaseConfirmation.Numbers(BuyingGame.Sanitize(price->NodeText.ToString()));
            if (numbers.Count == 1) shown = numbers.First();
        }
        return new(numeric->Value, numeric->Data.Min, numeric->Data.Max, shown);
    }

    private static AtkComponentNumericInput* Quantity(int row, out AtkComponentBase* component)
    {
        component = null;
        var list = List();
        if (row < 0 || row >= list->GetItemCount()) throw new InvalidOperationException($"The shop window has no row {row}.");
        var renderer = list->GetItemRenderer(row);
        if (renderer == null || renderer->ListItemIndex != row) return null;
        component = (AtkComponentBase*)renderer;
        var node = component->GetNodeById(QuantityNode);
        var numeric = node == null ? null : node->GetAsAtkComponentNumericInput();
        if (numeric == null)
            throw new InvalidOperationException("The row has no quantity field where the recorded window had one.");
        return numeric;
    }

    /// <summary>Scrolls the list so the row is built. Changes nothing but the view.</summary>
    public bool ScrollTo(int row)
    {
        if (!plugin.Pacing.TryAcquire("Scroll the shop list")) return false;
        List()->CenterScrollOnItem((short)row);
        return true;
    }

    /// <summary>
    /// Puts a number in the row's quantity field. The field itself then sends the window the value event that a
    /// change by hand sends: the recorded run of 2026-11-28 showed that event arrive from this call alone, and the
    /// window took the quantity (3 for 60). So no second event is sent. Whether the window took it is still checked
    /// afterwards, by the row's price and then by the question; nothing is bought here.
    /// </summary>
    public bool SetQuantity(int row, int quantity)
    {
        var numeric = Quantity(row, out _);
        if (numeric == null) return false;
        if (quantity < numeric->Data.Min || quantity > numeric->Data.Max)
            throw new InvalidOperationException($"The quantity field takes {numeric->Data.Min} to {numeric->Data.Max}, not {quantity}.");
        if (!plugin.Pacing.TryAcquire($"Set the exchange quantity to {quantity}")) return false;
        numeric->SetValue(quantity);
        return true;
    }

    /// <summary>The row click the recordings showed: a list item click with the row number. It opens the question.</summary>
    public bool ClickRow(int row, string what)
    {
        var list = List();
        var renderer = list->GetItemRenderer(row);
        if (renderer == null || renderer->ListItemIndex != row) return false;
        if (!plugin.Pacing.TryAcquire("Select the exchange: " + what)) return false;
        list->DispatchItemEvent(row, AtkEventType.ListItemClick);
        return true;
    }

    public ExchangeQuestionState? Question()
    {
        var dialog = Ready(QuestionWindow);
        if (dialog == null) return null;
        if (dialog->AtkValues == null || dialog->AtkValuesCount < ExchangeQuestion.ValuesNeeded)
            throw new InvalidOperationException("The question window is laid out differently from the recorded one. Nothing was answered.");
        var values = dialog->AtkValues;
        uint? item = (values[ExchangeQuestion.ItemId].Type & AtkValueType.TypeMask) == AtkValueType.UInt ? values[ExchangeQuestion.ItemId].UInt : null;
        int? quantity = (values[ExchangeQuestion.Quantity].Type & AtkValueType.TypeMask) == AtkValueType.Int ? values[ExchangeQuestion.Quantity].Int : null;
        return new(BuyingGame.Sanitize(Text(&values[ExchangeQuestion.Text])), Text(&values[ExchangeQuestion.Yes]),
            Text(&values[ExchangeQuestion.No]), item, quantity);
    }

    private static string Text(AtkValue* value) =>
        (value->Type & AtkValueType.TypeMask) is AtkValueType.String or AtkValueType.ConstString or AtkValueType.ManagedString
            ? value->String.ToString() : "";

    /// <summary>
    /// Presses the question's own button with this label, through the button's registered click, as market purchases
    /// do. The labels come from the question's own values, so no text is assumed.
    /// </summary>
    public bool Answer(string label, string action, Action? beforeClick = null)
    {
        var dialog = Ready(QuestionWindow);
        if (dialog == null) return false;
        if (string.IsNullOrWhiteSpace(label)) throw new InvalidOperationException("The question has no labelled button. Nothing was answered.");
        var button = BuyingGame.Affirmative(dialog, label);
        if (button == null)
            throw new InvalidOperationException($"No \"{label}\" button on the question; nothing was clicked. " +
                $"Buttons found: {BuyingGame.Buttons(dialog)}.");
        return NativeUi.Click(plugin, button, action, beforeClick);
    }

    /// <summary>Closes the shop window the way the listings window is closed, and reports true once it has gone.</summary>
    public bool Close()
    {
        var addon = Ready(ShopWindow);
        if (addon == null)
        {
            if (ShopLoaded) return false; // still opening or closing
            closeSent = false;
            return true;
        }
        if (closeSent) return false;
        if (!plugin.Pacing.TryAcquire("Close the shop window")) return false;
        closeSent = true;
        addon->Close(true);
        return false; // Seen gone on a later tick.
    }
}
