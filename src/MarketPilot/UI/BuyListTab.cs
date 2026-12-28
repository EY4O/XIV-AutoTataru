using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Config;
using MarketPilot.Core.Import;
using MarketPilot.Core.Shops;
using MarketPilot.Core.Tasks;
using MarketPilot.Core.Vendors;
using MarketPilot.Game;

namespace MarketPilot.UI;

/// <summary>Buy list: run controls, search-to-add, table and per-item editor, laid out like the Sell List (D-054).</summary>
public sealed class BuyListTab(Plugin plugin)
{
    private string search = string.Empty;
    private string lastSearch = string.Empty;
    private string filter = string.Empty;
    private IReadOnlyList<ItemInfo> results = [];
    private Guid? selectedId;
    private Guid? selectedGroupId;
    private Guid? addTarget;
    private string newGroup = string.Empty;
    private bool confirmRemove;
    private readonly Widgets.Reveal reveal = new();
    private readonly HashSet<Guid> collapsed = [];

    /// <summary>Each entry's merged purchase this frame, keyed by entry id (D-086).</summary>
    private Dictionary<Guid, MergedBuy> merged = [];

    public void Draw()
    {
        var settings = plugin.Settings.Buying;
        merged = BuyEntries.Merge(settings).SelectMany(m => m.Sources.Select(s => (s.Id, m)))
            .ToDictionary(p => p.Id, p => p.m);
        if (addTarget is { } target && settings.Groups.All(g => g.Id != target)) addTarget = null;

        DrawRunControls(settings);
        DrawAddRow(settings);
        ImGui.SetNextItemWidth(Widgets.Px(340));
        ImGui.InputTextWithHint("##buyFilter", "Filter list: name, item ID, quality, group or status", ref filter, 128);
        ImGui.SameLine();
        DrawNewGroup(settings);

        // The list takes what the editor leaves, and never less than a few rows (D-132): with a route, a currency
        // approval and an editor all open it used to shrink to nothing.
        var selectedItem = settings.Items.FirstOrDefault(i => i.Id == selectedId);
        var selectedGroup = selectedItem == null ? settings.Groups.FirstOrDefault(g => g.Id == selectedGroupId) : null;
        var editor = selectedItem is { Source: BuySource.CurrencyShop } ? "##buyCurrencyCard"
            : selectedItem != null ? "##buyEditorCard" : selectedGroup != null ? "##buyGroupCard" : null;
        using (var child = ImRaii.Child("##buyTable", new Vector2(0, Widgets.HeightAbove(editor))))
        {
            if (child.Success) DrawTable(settings);
        }
        if (editor != null)
            using (Theme.Card(editor, Tone.Accent))
            {
                if (selectedItem != null) DrawEditor(settings, selectedItem);
                else if (selectedGroup != null) DrawGroupEditor(settings, selectedGroup);
            }
        reveal.After(selectedItem?.Id ?? selectedGroup?.Id);
    }

    private void DrawNewGroup(BuyingSettings settings)
    {
        ImGui.SetNextItemWidth(Widgets.Px(180));
        ImGui.InputTextWithHint("##buyNewGroup", "New group name", ref newGroup, 64);
        ImGui.SameLine();
        var name = newGroup.Trim();
        using (ImRaii.Disabled(name.Length == 0))
        {
            if (ImGui.Button("Create group"))
            {
                var group = new BuyGroup { Name = name };
                settings.Groups.Add(group);
                addTarget = group.Id; // New items go straight into the group just made.
                newGroup = string.Empty;
                plugin.Decisions.Record("BuyGroup", "Created", $"Group \"{name}\" created by user.");
                plugin.MarkDirty();
            }
        }
        Tip("A group is switched on, off or removed as one. The same item may sit in several groups; a run buys " +
            "them together.");
        Widgets.SameLineIfRoom("Import from Teamcraft");
        using (ImRaii.Disabled(plugin.RunActive))
        {
            if (ImGui.Button("Import from Teamcraft")) plugin.TeamcraftImport.Open(null);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(plugin.RunActive ? "A run is active; import when it ends."
                : "Paste a list copied with Teamcraft's \"Copy as text\" into a new group. Raw materials are ticked by default.");
    }

    private void DrawRunControls(BuyingSettings settings)
    {
        if (!MarketPilot.Tasks.BuyRun.EnglishClient)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning))
                ImGui.TextWrapped("! " + MarketPilot.Tasks.BuyRun.NotEnglish + " Scan prices still works.");
        // Buy here is this world only, on the saved budget (M18e, D-123): the run that visited every ticked world is gone.
        var saved = settings.MaxSpendPerRun;
        using (ImRaii.Disabled(!settings.Enabled))
        {
            if (ImGui.Button("Buy here###buyNow")) plugin.Buying.Start();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!settings.Enabled ? "Buying is off. Turn it on in Settings > Buying."
                : saved == 0 ? "Buy here needs a saved run budget: Settings > Buying > Maximum spend per run. " +
                               "Or press Shop: it proposes a budget for you to approve."
                : $"Buys on this world only, straight from the live board, with your saved run budget of {saved:N0} gil. " +
                  "No price scan. If the board is not open, I walk to it; with no board in this zone, I teleport to a " +
                  "city whose board I know, at the usual fee." +
                  (plugin.Shopping.RouteUsable && plugin.Shopping.Route is { Travels: true }
                      ? " It ignores the route below; to follow that, use Approve and run." : ""));
        ImGui.SameLine();
        if (Theme.DangerButton("STOP##buy")) plugin.EmergencyStop("Buy tab stop");
        ImGui.SameLine(0, Widgets.Px(24));
        using (ImRaii.Disabled(plugin.Shopping.Running))
        {
            // The accent marks the next step (user request 2026-09-24, D-111): Shop until a route can be approved, then
            // "Approve and run" alone. A stale or empty route makes Shop the next step again.
            var scanNext = !plugin.Shopping.RouteUsable;
            if (scanNext ? Theme.PrimaryButton("Shop###shopScan") : ImGui.Button("Shop###shopScan")) plugin.Shopping.Start();
        }
        Tip("Ask Universalis where each enabled entry is cheapest across your data centre, then show the route and a run " +
            "budget for you to approve. Reads prices only: nothing travels and nothing is bought until you approve, and " +
            "the live board still decides every purchase.");
        ImGui.SameLine();
        if (ImGui.Button("Buying settings")) plugin.ToggleConfigUi();
        ImGui.SameLine();
        ImGui.TextDisabled(!settings.Enabled ? "Buying is off"
            : saved > 0 ? $"Saved limit {saved:N0} gil/run" : "No saved limit: Shop asks each run");
        Tip("Shop proposes a run budget and you approve it for that one run. Settings > Buying > Maximum spend per run " +
            "is an upper limit for it, and the budget of Buy here.");

        var run = plugin.Buying;
        if (run.Running || run.Status != "Idle" || run.Spent > 0)
            ImGui.TextWrapped(run.Status + (run.Budget > 0 || run.Spent > 0
                ? $"  ·  {run.Spent:N0} gil reserved" + (run.Budget > 0 ? $" of {run.Budget:N0}" : "") : ""));
        if (plugin.Buying.CleanupPending && ImGui.Button("Retry travel stop")) plugin.Buying.Stop();
        DrawReceipt("##marketReceipt", plugin.Buying.Running, plugin.Buying.Receipt, plugin.Buying.EndedEarly);
        DrawReceipt("##currencyReceipt", plugin.CurrencyRuns.Running, plugin.CurrencyRuns.Receipt, plugin.CurrencyRuns.EndedEarly);
        DrawCurrencyRun(settings);
        DrawScan();
    }

    private readonly HashSet<string> dismissed = [];

    /// <summary>What the last run bought, until it is dismissed or another run starts (D-132).</summary>
    private void DrawReceipt(string id, bool running, RunReceipt receipt, bool early)
    {
        if (running || receipt.Empty) { dismissed.Remove(id); return; }
        if (dismissed.Contains(id)) return;
        using var card = Theme.Card(id, early ? Tone.Warning : Tone.Success);
        ImGui.AlignTextToFramePadding();
        Theme.Icon(early ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.CheckCircle, early ? Theme.Warning : Theme.Success);
        ImGui.SameLine();
        ImGui.TextUnformatted(early ? "The last run ended early" : "The last run is complete");
        ImGui.SameLine();
        var width = ImGui.CalcTextSize("Dismiss").X + ImGui.GetStyle().FramePadding.X * 2;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - width));
        if (ImGui.Button("Dismiss")) dismissed.Add(id);
        ImGui.TextWrapped(early ? receipt.AfterEarlyStop() ?? "" : $"Bought {receipt.Summary()}.");
    }

    private void DrawAddRow(BuyingSettings settings)
    {
        ImGui.SetNextItemWidth(Widgets.Px(340));
        ImGui.InputTextWithHint("##buyAddSearch", "Add item: type a name or item ID", ref search, 100);
        // Items a currency shop gives are found too, though most cannot go on the market board (M20a, D-125). The shop
        // sheets load in the background, so a search made before they were ready is made again once they are.
        var shops = plugin.CurrencyShops;
        if (search != lastSearch || (search.Length > 0 && shops.Ready != searchedWithShops))
        {
            lastSearch = search;
            searchedWithShops = shops.Ready;
            results = plugin.Items.Search(search, shops.Index.Sells);
            offerPick = null;
        }
        if (settings.Groups.Count > 0)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Widgets.Px(180));
            using (var combo = ImRaii.Combo("##buyAddTarget", "Add to: " + GroupName(settings, addTarget)))
            {
                if (combo.Success)
                {
                    if (ImGui.Selectable("Ungrouped", addTarget == null)) addTarget = null;
                    foreach (var g in settings.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        using var gid = ImRaii.PushId(g.Id.ToString());
                        if (ImGui.Selectable(g.Name, addTarget == g.Id)) addTarget = g.Id;
                    }
                }
            }
            Tip("Which group a new item is added to.");
        }
        const string hint = "whole stacks only; caps and travel are in Settings > Buying";
        Widgets.SameLineIfRoom(ImGui.CalcTextSize(hint).X);
        ImGui.TextDisabled(hint);

        if (offerPick is { } pick) { DrawOfferPick(settings, pick); return; }
        if (results.Count == 0) return;
        using var child = ImRaii.Child("##buySearchResults",
            new Vector2(0, Math.Min(results.Count, 6) * ImGui.GetFrameHeightWithSpacing() + 4), true);
        if (!child.Success) return;
        foreach (var r in results)
        {
            using var id = ImRaii.PushId((int)r.Id);
            Widgets.ItemIcon(plugin, r.Id);
            var gil = plugin.Vendors.Index.GilPrice(r.Id);
            if (gil != null || shops.Index.Sells(r.Id))
            {
                if (ImGui.Button("Vendors"))
                {
                    offerPick = new(r, shops.OffersFor(r.Id), gil, NearestVendor(r.Id));
                    return;
                }
                Tip("NPCs sell this item, for gil or for a currency (tomestones, scrips, seals, tokens). See who, where and " +
                    "for how much, then choose. Press the item's name instead to add it for the market board.");
                ImGui.SameLine();
            }
            var label = (r.IsMarketable ? $"{r.Name}  (#{r.Id})" : $"{r.Name}  (#{r.Id}, not marketable)") +
                (gil is { } price ? $"  ·  {price:N0} gil from an NPC" : "");
            using (ImRaii.Disabled(!r.IsMarketable))
            {
                if (ImGui.Selectable(label))
                {
                    AddMarketEntry(settings, r);
                    return;
                }
            }
        }
    }

    /// <summary>Adds the item for the market board, or opens the entry that is already there.</summary>
    private void AddMarketEntry(BuyingSettings settings, ItemInfo info)
    {
        // One NQ entry per item in each group; other groups may ask for the same item (D-086).
        var item = settings.Items.FirstOrDefault(i => i.Source == BuySource.Market && i.ItemId == info.Id && !i.Hq &&
            settings.GroupOf(i)?.Id == addTarget);
        if (item == null)
        {
            item = new BuyItem { ItemId = info.Id, Name = info.Name, GroupId = addTarget, Limits = LimitMode.Auto };
            settings.Items.Add(item);
            plugin.MarkDirty();
        }
        selectedId = item.Id; // Open the editor: quantity and stock mode are worth a look.
        selectedGroupId = null;
        offerPick = null;
        search = lastSearch = string.Empty;
        results = [];
    }

    /// <summary>The gil vendor a price scan would name (D-091): in this zone, else in the preferred city, else the cheapest teleport.</summary>
    private VendorOffer? NearestVendor(uint itemId) => VendorChoice.Choose(plugin.Vendors.OffersFor(itemId),
        Plugin.ClientState.TerritoryType, MarketPilot.Game.Travel.Preferred, MarketPilot.Game.Travel.TeleportRank);

    private void DrawTable(BuyingSettings settings)
    {
        if (settings.Items.Count == 0 && settings.Groups.Count == 0)
        {
            Theme.Empty(FontAwesomeIcon.ShoppingBasket, "Nothing to buy yet",
                "Search above to add an item. Its price ceiling and budget are worked out for you.");
            ImGui.Spacing();
            Theme.CenterNext(ImGui.CalcTextSize("Import from Teamcraft").X + ImGui.GetStyle().FramePadding.X * 2);
            using (ImRaii.Disabled(plugin.RunActive))
                if (ImGui.Button("Import from Teamcraft##empty")) plugin.TeamcraftImport.Open(null);
            return;
        }

        using var table = Widgets.ListTable("##buyRows", 9, 940);
        if (!table.Success) return;

        ImGui.TableSetupScrollFreeze(3, 1);
        ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(30));
        ImGui.TableSetupColumn("Stock", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(58));
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.DefaultSort);
        ImGui.TableSetupColumn("Q", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(36));
        ImGui.TableSetupColumn("Qty.", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(54));
        ImGui.TableSetupColumn("Holding", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(100));
        ImGui.TableSetupColumn("Max Gil / Unit", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(118));
        ImGui.TableSetupColumn("Budget", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(98));
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(164));
        ImGui.TableHeadersRow();

        var rows = settings.Items.Where(i => filter.Length == 0 ||
            $"{i.Name} {i.ItemId} {(i.Hq ? "HQ" : "NQ")} {GroupName(settings, i.GroupId)} {Status(settings, i) ?? "Ready"}"
                .Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var sort = ImGui.TableGetSortSpecs();
        if (!sort.IsNull && sort.SpecsCount > 0)
        {
            var column = sort.Specs.ColumnIndex;
            var descending = sort.Specs.SortDirection == ImGuiSortDirection.Descending;
            var comparer = Comparer<object?>.Create((a, b) => a == null ? (b == null ? 0 : -1) : b == null ? 1 :
                a is string text ? StringComparer.OrdinalIgnoreCase.Compare(text, b.ToString()) : ((IComparable)a).CompareTo(b));
            rows = (descending ? rows.OrderByDescending(i => SortValue(settings, i, column), comparer) :
                rows.OrderBy(i => SortValue(settings, i, column), comparer)).ToList();
            sort.SpecsDirty = false;
        }

        // Without groups the table looks as it always did. With them, ungrouped entries come first, then each group
        // under its own header, sorted within the group.
        if (settings.Groups.Count == 0) { DrawRows(settings, rows, false); return; }
        var ungrouped = rows.Where(i => settings.GroupOf(i) == null).ToList();
        if (ungrouped.Count > 0 && GroupRow(settings, null, ungrouped.Count)) DrawRows(settings, ungrouped, true);
        foreach (var group in settings.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            var members = rows.Where(i => i.GroupId == group.Id).ToList();
            if (filter.Length > 0 && members.Count == 0) continue;
            using var gid = ImRaii.PushId(group.Id.ToString());
            if (GroupRow(settings, group, members.Count)) DrawRows(settings, members, true);
        }
    }

    /// <summary>A group's header row; returns whether its entries are shown.</summary>
    private bool GroupRow(BuyingSettings settings, BuyGroup? group, int count)
    {
        var key = group?.Id ?? Guid.Empty;
        ImGui.TableNextRow();
        if (group is { Enabled: false }) Theme.TintRow(Tone.Neutral, 0.10f); else Theme.TintRow(Tone.Accent, 0.12f);
        ImGui.TableNextColumn();
        if (group != null)
        {
            var on = group.Enabled;
            if (ImGui.Checkbox("##groupOn", ref on))
            {
                group.Enabled = on;
                plugin.Decisions.Record("BuyGroup", on ? "Switched on" : "Switched off",
                    $"Group \"{group.Name}\" switched {(on ? "on" : "off")} by user.");
                plugin.MarkDirty();
            }
            Tip("Include this whole group in buy runs and price scans. Each entry's own On box still applies.");
        }
        ImGui.TableNextColumn();
        ImGui.TableNextColumn();
        ImGui.SetNextItemOpen(filter.Length > 0 || !collapsed.Contains(key), ImGuiCond.Always);
        var label = group?.Name ?? "Ungrouped";
        bool open;
        ImGui.AlignTextToFramePadding();
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, group is { Enabled: false }))
            open = ImGui.TreeNodeEx("##group", ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.AllowItemOverlap, label);
        if (ImGui.IsItemClicked() && filter.Length == 0) { if (!collapsed.Remove(key)) collapsed.Add(key); }
        ImGui.SameLine();
        ImGui.TextDisabled($"{count:N0}{(group is { Enabled: false } ? " · off" : "")}");
        if (group == null) return open;
        if (group.Source != "Manual")
        {
            ImGui.SameLine();
            ImGui.TextDisabled("· " + group.Source);
            if (group.ImportedAt is { } at) Tip($"Imported {at.ToLocalTime():yyyy-MM-dd HH:mm}.");
        }

        for (var column = 3; column < 8; column++) ImGui.TableNextColumn();
        ImGui.TableNextColumn();
        if (ImGui.Button("Edit group")) { selectedGroupId = group.Id; selectedId = null; confirmRemove = false; }
        return open;
    }

    private void DrawRows(BuyingSettings settings, List<BuyItem> rows, bool indent)
    {
        foreach (var item in rows)
        {
            using var id = ImRaii.PushId(item.Id.ToString());
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            var enabled = item.Enabled;
            var locked = BuyImport.NeedsLimits(settings, item) && !item.Enabled;
            using (ImRaii.Disabled(locked))
            {
                if (ImGui.Checkbox("##on", ref enabled)) { item.Enabled = enabled; plugin.MarkDirty(); }
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(locked ? LimitsFirst : "Include this entry in buy runs.");

            ImGui.TableNextColumn();
            var stock = item.KeepInStock;
            if (ImGui.Checkbox("##stock", ref stock)) { item.KeepInStock = stock; plugin.MarkDirty(); }
            Tip(stock
                ? "Keeping a stock level: a run tops up to Qty. and buys nothing while you already hold that many."
                : "Off: Qty. is how many to buy in one run, whatever you already hold.");

            ImGui.TableNextColumn();
            using var quiet = ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, !item.Enabled || settings.GroupOf(item) is { Enabled: false });
            if (indent) ImGui.Indent();
            if (Widgets.ItemRow(plugin, item.ItemId, item.Hq, item.Name, selectedId == item.Id))
            { selectedId = selectedId == item.Id ? null : item.Id; selectedGroupId = null; }
            if (indent) ImGui.Unindent();
            var currency = item.Source == BuySource.CurrencyShop;
            if (currency) CurrencyTag(item); else VendorTag(item);

            ImGui.TableNextColumn(); ImGui.Text(item.Hq ? "HQ" : "NQ");
            ImGui.TableNextColumn(); Widgets.Number(item.Quantity.ToString("N0"));

            ImGui.TableNextColumn(); Holding(item);
            // A currency-shop entry has no gil limits: these two columns show its cost and what is held (user decision
            // 2026-11-28, D-125).
            ImGui.TableNextColumn(); if (currency) CostCell(item); else LimitCell(item, ceiling: true);
            ImGui.TableNextColumn(); if (currency) HeldCell(item); else LimitCell(item, ceiling: false);

            ImGui.TableNextColumn();
            var skip = Status(settings, item);
            if (currency)
            {
                var (label, tone, why) = CurrencyStatus(settings, item);
                Theme.Pill(label, tone, ImGui.GetContentRegionAvail().X);
                Tip(why + HowItIsBought);
            }
            else if (skip != null)
            {
                var (label, tone) = StatusPill(skip);
                Theme.Pill(label, tone, ImGui.GetContentRegionAvail().X);
                Tip(skip);
            }
            else if (Effective(item).Unlimited)
            {
                Theme.Pill("Estinien mode", Tone.Warning);
                Tip($"{EstinienWarning}\n\n{EstinienBudget(settings)}");
            }
            else if (merged.TryGetValue(item.Id, out var m) && m.Sources.Count > 1)
            {
                Theme.Pill("Ready (combined)", Tone.Success);
                Tip(Combined(settings, m));
            }
            else Theme.Pill("Ready", Tone.Success);
        }
    }

    /// <summary>
    /// M12 stage 1 (D-090): say which NPCs sell this item for gil and where. Information only; runs still buy from
    /// the market board.
    /// </summary>
    private void VendorTag(BuyItem item)
    {
        var offers = plugin.Vendors.OffersFor(item.ItemId);
        var unknown = plugin.Vendors.LocationUnknown(item.ItemId);
        if (offers.Count == 0 && !plugin.Vendors.Index.QuestOnly(item.ItemId) && !unknown) return;
        ImGui.SameLine();
        ImGui.TextDisabled(offers.Count > 0 ? $"NPC {offers[0].Price:N0}g" : unknown ? "NPC (where?)" : "NPC (quest)");
        if (!ImGui.IsItemHovered()) return;
        if (offers.Count == 0)
        {
            ImGui.SetTooltip(unknown
                ? "Sold by NPCs for gil, but where they stand is not known yet. Walk past one (a city's material " +
                  "supplier, say) and AutoTataru will remember the spot."
                : "Sold by NPCs only after a quest, so AutoTataru does not offer it as a vendor purchase.");
            return;
        }
        ImGui.SetTooltip(VendorList(offers) + "\n\nThe price is the item's standard vendor price. " + (plugin.Settings.Buying.VendorItemsOnMarket
                ? "Settings > Buying lets runs buy vendor items on the market board, so this is information only."
                : "Runs never pay the board more than a reachable NPC, and Scan prices leaves cheaper-from-NPC items " +
                  "for you to buy there. Settings > Buying can let the board buy them instead."));
    }

    private static string VendorList(IReadOnlyList<VendorOffer> offers) =>
        $"Sold by {offers.Count} NPC placement(s) for gil:\n" + string.Join("\n", offers.Take(8).Select(o =>
            $"{o.NpcName} — {o.Place.Zone}" + (o.Place.HasAetheryte ? "" : " (no aetheryte in this zone)") +
            (o.Learned ? " (seen in game)" : "") + $", {o.Price:N0} gil")) +
        (offers.Count > 8 ? $"\n…and {offers.Count - 8} more." : "");

    /// <summary>What a run actually buys for this entry: the entry itself, or the combination it is part of.</summary>
    private BuyItem Effective(BuyItem item) => merged.TryGetValue(item.Id, out var m) ? m.Item : item;

    private static string GroupName(BuyingSettings settings, Guid? id) =>
        id is { } g ? settings.Groups.FirstOrDefault(x => x.Id == g)?.Name ?? "Ungrouped" : "Ungrouped";

    private static string Combined(BuyingSettings settings, MergedBuy m) =>
        $"{m.Sources.Count} entries for this item buy together: " +
        string.Join(", ", m.Sources.Select(s => GroupName(settings, s.GroupId))) + ".\n" +
        (m.Item.KeepInStock ? $"Keep {m.Item.Quantity:N0} in stock (the highest level asked)"
            : $"Buy {m.Item.Quantity:N0} per run (the quantities added up)") +
        $"; ceiling {(m.Item.MaxUnitPrice > 0 ? m.Item.MaxUnitPrice.ToString("N0") + " gil/unit (the lowest set)" : "none")}; " +
        $"budget {(m.Item.MaxSpend > 0 ? m.Item.MaxSpend.ToString("N0") + " gil (the set budgets added up)" : "none")}; " +
        $"overshoot {(m.Item.AllowOvershoot ? $"up to {m.Item.MaxOvershootPercent}%" : "off")}.";

    private void DrawGroupEditor(BuyingSettings settings, BuyGroup group)
    {
        var count = settings.Items.Count(i => i.GroupId == group.Id);
        ImGui.AlignTextToFramePadding();
        Theme.Icon(FontAwesomeIcon.FolderOpen, Theme.AccentText);
        ImGui.SameLine();
        ImGui.TextUnformatted(group.Name);
        if (!confirmRemove)
        {
            if (Widgets.EditorButtons("Remove group", out var remove)) selectedGroupId = null;
            Tip("Removes the group and every entry in it. Move entries you want to keep to another group first.");
            if (remove) confirmRemove = true;
        }
        else
        {
            ImGui.SameLine(0, Widgets.Px(24));
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning))
                ImGui.TextUnformatted($"Remove it and its {count:N0} entr{(count == 1 ? "y" : "ies")}?");
            ImGui.SameLine();
            if (Theme.DangerButton("Yes, remove"))
            {
                settings.Items.RemoveAll(i => i.GroupId == group.Id);
                settings.Groups.Remove(group);
                plugin.Decisions.Record("BuyGroup", "Removed", $"Group \"{group.Name}\" and its {count:N0} entries removed by user.");
                selectedGroupId = null; confirmRemove = false;
                plugin.MarkDirty();
                return;
            }
            ImGui.SameLine();
            if (ImGui.Button("Cancel")) confirmRemove = false;
        }

        var name = group.Name;
        ImGui.SetNextItemWidth(Widgets.Px(240));
        if (ImGui.InputTextWithHint("Name##groupName", "Group name", ref name, 64) && name.Trim().Length > 0)
        {
            group.Name = name.Trim();
            plugin.MarkDirty();
        }
        var enabled = group.Enabled;
        if (ImGui.Checkbox("Enabled##groupEnabled", ref enabled))
        {
            group.Enabled = enabled;
            plugin.Decisions.Record("BuyGroup", enabled ? "Switched on" : "Switched off",
                $"Group \"{group.Name}\" switched {(enabled ? "on" : "off")} by user.");
            plugin.MarkDirty();
        }
        ImGui.SameLine();
        ImGui.TextDisabled(group.Source == "Manual" ? $"{count:N0} entries; created by hand."
            : $"{count:N0} entries; from {group.Source}" +
              (group.ImportedAt is { } at ? $", imported {at.ToLocalTime():yyyy-MM-dd HH:mm}." : "."));

        var busy = plugin.RunActive || plugin.ImportLimits.Running;
        using (ImRaii.Disabled(busy))
        {
            if (group.Source == BuyImport.Source)
            {
                if (ImGui.Button("Re-import from Teamcraft")) plugin.TeamcraftImport.Open(group.Id);
                Tip("Paste the list again to update quantities. Limits and on/off states you set are kept.");
                ImGui.SameLine();
            }
            if (ImGui.Button("Fill in missing limits")) plugin.ImportLimits.Start(group);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(busy ? "Wait for the active run or price check to finish."
                : "For entries using their own limits (Automatic limits off) that are missing a ceiling or budget: fills " +
                  $"only the missing values from the median of recent sales on your data centre plus {settings.ImportMarginPercent}%. " +
                  "Entries on automatic limits need nothing.");
        if (plugin.ImportLimits.Status.Length > 0) ImGui.TextDisabled(plugin.ImportLimits.Status);
    }

    /// <summary>
    /// What a currency run would buy now, the totals it may spend, and the one approval (M20c, D-128). Nothing talks to
    /// an NPC until the button is pressed, and the run cannot spend more than the totals shown on it.
    /// </summary>
    private void DrawCurrencyRun(BuyingSettings settings)
    {
        var run = plugin.CurrencyRuns;
        var plan = run.Preview();
        if (plan.Stops.Count == 0 && !run.Running) return;
        using var card = Theme.Card("##currencyCard", plan.Buys ? Tone.Accent : Tone.Neutral);
        using var node = ImRaii.TreeNode("Currency shops###currencyRun", ImGuiTreeNodeFlags.DefaultOpen);
        if (run.Status != "Idle") { ImGui.SameLine(); ImGui.TextDisabled(run.Status); }
        if (!node.Success) return;
        foreach (var stop in plan.Stops)
        {
            var request = stop.Request;
            Widgets.ItemIcon(plugin, request.ItemId);
            if (stop.Planned > 0)
                ImGui.TextWrapped($"{request.Name}: {stop.Planned:N0} for " +
                    CostText(request.Costs!.Select(c => new CurrencyAmount(c.ItemId, (uint)Math.Min((ulong)c.Amount * (ulong)stop.Planned, uint.MaxValue))).ToList(), false) +
                    $", from {request.NpcName} ({request.Zone})." + (request.Route.Length > 0 ? " " + request.Route : "") +
                    (stop.Planned < stop.Wanted ? $" {stop.Wanted:N0} are wanted; you hold enough for {stop.Planned:N0}." : ""));
            else
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
                    ImGui.TextWrapped($"{request.Name}: not bought. {stop.Skip}");
        }
        var totals = plan.Totals.Select(t => new CurrencyAmount(t.Key, t.Value)).ToList();
        var busy = plugin.RunActive;
        using (ImRaii.Disabled(!plan.Buys || busy || !settings.Enabled || plugin.Halt.IsHalted))
        {
            if (Theme.PrimaryButton(plan.Buys ? $"Approve {CostText(totals, true)} and exchange###approveCurrency"
                    : "Approve and exchange###approveCurrency"))
                run.Start(plan.Totals);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!settings.Enabled ? "Buying is off. Turn it on in Settings > Buying."
                : plugin.Halt.IsHalted ? "Halted. Clear the halt first."
                : busy ? "Another run is active."
                : !plan.Buys ? "Nothing can be bought now. Each line above says why."
                : "I go to the NPC, open the shop and exchange. For an NPC in another zone I use the game's teleport at " +
                  "its usual fee, and the city aethernet through Lifestream when that saves a walk. The run spends at most " +
                  $"{CostText(totals, false)}. Before each \"Yes\" I check the item, the quantity and the cost in the game's " +
                  "question; after each exchange I check your bags and your currency. STOP halts it at any point.");
        if (!run.Running) return;
        ImGui.SameLine();
        ImGui.TextDisabled("Reserved: " + run.SpentText());
    }

    /// <summary>Where Universalis says each entry is cheapest. Advisory: the live board decides every purchase.</summary>
    private void DrawScan()
    {
        var scanner = plugin.Shopping;
        if (!scanner.Attempted) return;
        using var card = Theme.Card("##scanCard", scanner.RouteUsable ? Tone.Accent : Tone.Neutral);
        using var node = ImRaii.TreeNode("Cheapest worlds###buyScan", ImGuiTreeNodeFlags.DefaultOpen);
        if (scanner.Running || scanner.ScannedAt != null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(scanner.Running ? "scanning…" : "scanned " + Ago(scanner.ScannedAt!.Value));
        }
        if (!node.Success) return;
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(scanner.Status);
        if (scanner.Results.Count == 0) return;
        DrawRoute(scanner);
        DrawVendorPicks(scanner);

        // Folded, so the list below stays in view; what it would show missing is said here instead.
        var missing = scanner.Results.Where(r => r.Scan.Best == null && r.Vendor == null && r.Scan.Wanted > 0).ToList();
        if (missing.Count > 0)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning))
                ImGui.TextWrapped($"Not on this route: {string.Join(", ", missing.Select(r => r.Item.Name))}. The price table says why.");
        using var details = ImRaii.TreeNode($"Price table ({scanner.Results.Count:N0})###scanDetails");
        if (!details.Success) return;
        using var table = ImRaii.Table("##buyScanRows", 7, ImGuiTableFlags.RowBg | Widgets.TableLines |
            ImGuiTableFlags.SizingStretchProp);
        if (!table.Success) return;
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Wanted", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(60));
        ImGui.TableSetupColumn("Cheapest world", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(200));
        ImGui.TableSetupColumn("Units", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(56));
        ImGui.TableSetupColumn("Est. total", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(90));
        ImGui.TableSetupColumn("Saving vs here", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(110));
        ImGui.TableSetupColumn("Data age", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(74));
        ImGui.TableHeadersRow();

        foreach (var row in scanner.Results)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); Widgets.ItemIcon(plugin, row.Item.ItemId, row.Item.Hq); ImGui.TextUnformatted(row.Item.Name);
            ImGui.TableNextColumn(); Widgets.Number(row.Scan.Wanted.ToString("N0"));
            if (row.Vendor is { } npc)
            {
                ImGui.TableNextColumn();
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success)) ImGui.Text("NPC " + npc.Offer.NpcName);
                Tip($"{npc.Reason}\nLeft out of the route: buy it from {npc.Offer.NpcName} in {npc.Offer.Place.Zone} " +
                    "yourself.");
                ImGui.TableNextColumn(); Widgets.Number(npc.Units.ToString("N0"));
                ImGui.TableNextColumn(); Widgets.Number(npc.Total.ToString("N0"));
                Tip($"{npc.Offer.Price:N0} gil each, no market tax; the teleport fee is extra.");
                ImGui.TableNextColumn();
                if (npc.Saving is { } s and > 0)
                    using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success)) Widgets.Number(s.ToString("N0"));
                else { Widgets.Right("—"); ImGui.TextDisabled("—"); }
                ImGui.TableNextColumn(); ImGui.Text(Age(row.Age));
                continue;
            }
            if (row.Scan.Best is not { } best)
            {
                ImGui.TableNextColumn();
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(row.Scan.Note ?? "—");
                ImGui.TableNextColumn(); Widgets.Number("—");
                ImGui.TableNextColumn(); Widgets.Number("—");
                ImGui.TableNextColumn(); Widgets.Number("—");
                ImGui.TableNextColumn(); ImGui.Text(Age(row.Age));
                continue;
            }
            var here = best.WorldId == row.Scan.Home?.WorldId;
            ImGui.TableNextColumn();
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success, !here))
                ImGui.Text(here ? row.BestWorld + " (here)" : row.BestWorld);
            ImGui.TableNextColumn();
            Widgets.Number(best.Units.ToString("N0"));
            if (best.Units != row.Scan.Wanted) Tip($"{best.Units:N0} units in whole stacks against {row.Scan.Wanted:N0} wanted.");
            ImGui.TableNextColumn(); Widgets.Number(best.Total.ToString("N0"));
            Tip($"About {best.UnitCost:N0} gil per unit including an estimated {ShoppingScan.EstimatedTax:P0} tax.");
            ImGui.TableNextColumn();
            if (row.Scan.Saving is { } saving && saving > 0)
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success)) Widgets.Number(saving.ToString("N0"));
            else { Widgets.Right("—"); ImGui.TextDisabled("—"); }
            ImGui.TableNextColumn(); ImGui.Text(Age(row.Age));
            Tip($"How stale Universalis says its own data is for {row.Item.Name}.");
        }
    }

    /// <summary>The proposed route and its single approval. Nothing travels or is bought until this button is pressed.</summary>
    private void DrawRoute(MarketPilot.Tasks.ShoppingScanner scanner)
    {
        if (scanner.Route is not { } route) return;
        ImGui.Spacing();
        // Visiting another data centre: the route is for reading only; Buy here still works (M15).
        if (route.Note != null && route.Stops.Count == 0 || scanner.Visiting && route.Travels)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(scanner.Describe(route));
            return;
        }
        for (var i = 0; i < route.Stops.Count; i++)
        {
            var stop = route.Stops[i];
            var home = stop.WorldId == route.HomeWorldId;
            Theme.Pill($"{i + 1}  {scanner.NameOf(stop.WorldId)}{(home ? " (here)" : "")}", home ? Tone.Neutral : Tone.Accent);
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextWrapped(string.Join(", ", stop.Items.Select(x => $"{x.Offer.Units:N0} {x.Item.Name}")) +
                $"  ·  about {stop.EstimatedSpend:N0} gil");
        }
        ImGui.TextWrapped($"About {route.EstimatedSpend:N0} gil in all, {route.SavingSummary()}. Nothing moves until you approve it.");
        if (scanner.RouteNotes(route) is { Length: > 0 } notes)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(notes);
            if (route.Skipped.Count > 0)
                Tip("A world is skipped when its total saving is under Settings > Buying > minimum saving per world.");
        }
        // Lifestream chooses the arrival city; a board must be known there before a route can reach one.
        var arrival = plugin.Configuration.ArrivalTerritory is var known and not 0 ? known : Plugin.ClientState.TerritoryType;
        var located = plugin.Configuration.BoardSpots.Count > 0;
        if (route.Travels && located && !plugin.Configuration.BoardSpots.ContainsKey(arrival))
            ImGui.TextDisabled($"Arrivals land in territory {arrival}, where no board is known: each stop will " +
                "teleport to a city that has one, at the usual fee.");
        if (route.Travels && !located)
        {
            using var yellow = ImRaii.PushColor(ImGuiCol.Text, Theme.Warning);
            ImGui.TextWrapped("No market board has been located yet, so an arrival would have nowhere to go. " +
                "Open any city's market board once; I remember where it stands, and the run can then teleport there itself.");
        }
        var stale = !scanner.RouteUsable;
        var busy = plugin.Buying.Running || plugin.RunActive;
        var settings = plugin.Settings.Buying;
        var saved = settings.MaxSpendPerRun;
        var proposal = scanner.Proposal;
        // Each new scan puts its proposal in the field. The figure is the budget of one run and is never saved (D-123).
        if (figureFor != scanner.ScannedAt) { figureFor = scanner.ScannedAt; figure = proposal ?? 0; }
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Run budget for this route:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Widgets.Px(150));
        using (ImRaii.Disabled(busy))
            Widgets.OptionalGil("##approveFigure", figure, v => figure = v ?? 0);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("The most this run may spend, tax included. It starts at the proposed figure; make it lower " +
                "or higher before you approve. It is used for this run only and is not saved." +
                (saved > 0 ? $" Your saved limit is {saved:N0} gil." : ""));
        ImGui.SameLine();
        var refused = ShopApproval.Check(figure, saved);
        using (ImRaii.Disabled(stale || busy || !settings.Enabled || (route.Travels && !located) || refused != null))
        {
            if (Theme.PrimaryButton($"Approve {figure:N0} gil and run###approveRun")) plugin.Buying.Start(route, figure);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(stale ? scanner.Offer.Refusal ?? "Press Shop again."
                : busy ? "Another run is active."
                : !settings.Enabled ? "Buying is off. Turn it on in Settings > Buying."
                : route.Travels && !located ? "No board located yet; arrivals would have nothing to walk to."
                : refused ?? ((route.Travels
                    ? "Runs the whole route unattended: travel and buy at each stop, teleport fees extra" +
                      (settings.ReturnHome ? ", then return home" : "") + ". STOP halts it at any point."
                    : "Buys here; no world travel is needed for this plan. I walk to the market board if it is not open.") +
                    $" The run spends at most {figure:N0} gil" + (settings.FinishOrderOverBudget
                        ? ", except that one stack that completes an order may go past it, once (Settings > Buying)."
                        : ".")));
        // Said in the open, not only on hover: the button went grey because of something the player just did (D-135).
        if (!busy && scanner.Offer is { Used: false, Fresh: true, Refusal: { } changed })
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning)) ImGui.TextWrapped(changed);
        DrawBudgetNote(scanner, proposal, saved);
    }

    /// <summary>The run budget typed for the scanned route, and the scan it belongs to (M18e, D-123).</summary>
    private uint figure;
    private DateTimeOffset? figureFor;

    /// <summary>
    /// What finishing the list costs, how the proposed figure was made from it, and a warning when the typed figure is
    /// above the proposal (M18e, D-123; the cost line is D-119's). The route's own figure is what was planned; this is
    /// what the run may spend.
    /// </summary>
    private void DrawBudgetNote(MarketPilot.Tasks.ShoppingScanner scanner, uint? proposal, uint saved)
    {
        if (scanner.Tally is not { Needed: > 0 } tally || proposal is not { } proposed) return;
        var headroom = Math.Clamp(plugin.Settings.Buying.BudgetHeadroomPercent, 0, ShopApproval.MaxHeadroomPercent);
        var held = saved > 0 && proposed == saved; // the saved limit, not the headroom, decided the proposal
        using (ImRaii.PushColor(ImGuiCol.Text, proposed >= tally.Needed ? Theme.Success : Theme.Warning))
            ImGui.TextWrapped($"To finish the list: about {tally.Needed:N0} gil. Proposed budget {proposed:N0}: " +
                (held ? proposed >= tally.Needed ? "the estimate plus headroom, held at your saved limit."
                        : "your saved limit, which is less than the estimate."
                    : $"the estimate plus {headroom}% headroom, rounded up."));
        Tip("The estimate is every route entry bought in full on its route world, within its own ceiling and budget, with an " +
            $"estimated {ShoppingScan.EstimatedTax:P0} tax. Items cheaper from an NPC are left out: you buy those yourself. " +
            "The headroom is there because the live board differs from Universalis data; Settings > Buying > Budget " +
            "headroom changes it. The live board decides every purchase.");
        if (figure > proposed)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning))
                ImGui.TextUnformatted($"{figure - proposed:N0} gil above the proposed budget. Check the number before you approve.");
        else if (figure > 0 && figure < tally.Needed)
            ImGui.TextDisabled($"Below the estimate: the run stops buying at {figure:N0} gil, before the list is complete.");
        if (tally.Short.Count > 0)
            ImGui.TextDisabled($"Even then, whole stacks within their limits won't finish {string.Join(", ", tally.Short)}.");
    }

    /// <summary>Items an NPC sells for less than the market: left out of the route for the player to buy there (D-095).</summary>
    private void DrawVendorPicks(MarketPilot.Tasks.ShoppingScanner scanner)
    {
        var picks = scanner.Results.Where(r => r.Vendor != null).ToList();
        if (picks.Count == 0) return;
        ImGui.Spacing();
        ImGui.TextUnformatted($"Cheaper from NPCs ({picks.Count}), left out of the route for you to buy there:");
        foreach (var row in picks)
        {
            var pick = row.Vendor!;
            ImGui.BulletText($"{row.Item.Name}: {pick.Units:N0} from {pick.Offer.NpcName} ({pick.Offer.Place.Zone}) " +
                $"at {pick.Offer.Price:N0} gil" + (pick.Saving is { } s and > 0 ? $", saving about {s:N0}" : ""));
        }
        ImGui.TextDisabled("To buy these on the board instead, turn on Settings > Buying > Buy vendor items on the market board.");
    }

    private static string Age(TimeSpan age) => age < TimeSpan.Zero ? "?"
        : age.TotalMinutes < 90 ? $"{age.TotalMinutes:N0} min" : $"{age.TotalHours:N0} h";

    /// <summary>Held units against the wanted amount, like the Retainers tab's slot bar.</summary>
    private void Holding(BuyItem item)
    {
        var stock = plugin.Observations.StockOf(item.ItemId, item.Hq, plugin.Settings.Buying.StockOptions);
        var held = stock.Total;
        var target = Math.Max(1, item.Quantity);
        ImGui.ProgressBar(Math.Clamp((float)held / target, 0f, 1f),
            new Vector2(-1, ImGui.GetFrameHeight()), $"{held:N0} / {item.Quantity:N0}");
        if (!ImGui.IsItemHovered()) return;
        var summary = item.KeepInStock
            ? held >= item.Quantity
                ? $"Stocked: {held:N0} held, so a run buys none."
                : $"{held:N0} held of {item.Quantity:N0}; a run tops up the {item.Quantity - held:N0} missing."
            : $"{held:N0} held. This entry buys {item.Quantity:N0} per run regardless; tick Stock to top up instead.";
        var lines = stock.Sources.Select(s => $"{s.Label}: {s.Quantity:N0}" +
            (s.At is { } at ? $" (seen {Ago(at)})" : " (live)") + (s.Excluded is { } why ? $" — not counted: {why}" : ""));
        ImGui.SetTooltip(summary + "\n\n" + string.Join("\n", lines) +
            (plugin.Observations.SaddlebagLive ? "" : "\nThe saddlebag is counted as last seen; open it to refresh."));
    }

    private static string Ago(DateTimeOffset at)
    {
        var age = DateTimeOffset.UtcNow - at;
        return age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{age.TotalMinutes:N0} min ago"
            : age.TotalDays < 1 ? $"{age.TotalHours:N0} h ago" : $"{age.TotalDays:N0} d ago";
    }

    private long Held(BuyItem item) =>
        plugin.Observations.StockOf(item.ItemId, item.Hq, plugin.Settings.Buying.StockOptions).Total;

    private static void Limit(uint value, string what)
    {
        if (value > 0) { Widgets.Number(value.ToString("N0")); return; }
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning)) Widgets.Number("No limit");
        Tip($"No cap on {what}: this entry pays whatever the market asks, up to the run budget.");
    }

    /// <summary>The last automatic ceiling for this data centre and margin; one worked out under others is not shown (D-130).</summary>
    private AutoLimitBook.Entry? SavedLimit(BuyItem item) =>
        plugin.AutoLimitBook.Get(item.ItemId, item.Hq, Worlds.DataCentre, plugin.Settings.Buying.ImportMarginPercent);

    /// <summary>The ceiling or budget as a run would use it: the typed value, or the automatic one (D-094).</summary>
    private (uint? Value, string Reason)? AutoValue(BuyItem item, bool ceiling)
    {
        if (SavedLimit(item) is not { } entry) return null;
        if (entry.Ceiling is not { } c) return (null, entry.Reason);
        var capped = AutoLimits.Capped(c, item.MaxUnitPrice);
        if (ceiling) return (capped, entry.Reason);
        var wanted = item.KeepInStock ? (int)Math.Max(0, item.Quantity - Held(item)) : item.Quantity;
        return (AutoLimits.Capped(AutoLimits.Budget(capped, wanted), item.MaxSpend), entry.Reason);
    }

    private void LimitCell(BuyItem item, bool ceiling)
    {
        if (item.Limits == LimitMode.Manual)
        {
            Limit(ceiling ? item.MaxUnitPrice : item.MaxSpend, ceiling ? "gil per unit" : "gil for this entry in one run");
            return;
        }
        var at = SavedLimit(item)?.At;
        switch (AutoValue(item, ceiling))
        {
            case null:
                Widgets.Right("Auto"); ImGui.TextDisabled("Auto");
                Tip("Worked out from recent sales on your data centre when you Scan prices or start a run.");
                break;
            case ({ } value, var reason):
                Widgets.Number($"Auto {value:N0}");
                Tip($"{reason}\n{(ceiling ? "" : "Budget: that ceiling for the units still wanted, tax included. ")}" +
                    $"Worked out {Ago(at!.Value)}; a run works it out again if older than 20 minutes." +
                    ((ceiling ? item.MaxUnitPrice : item.MaxSpend) > 0 ? " Your typed cap applies." : ""));
                break;
            case (null, var reason):
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.AccentText)) Widgets.Number("Auto: none");
                Tip(reason + "\nThis entry buys nothing until there is more trade or you set your own limits.");
                break;
        }
    }

    private const string EstinienLead = "!!! With no Budget set, your hard earned gil is as safe as it would be " +
        "in Estinien's hands. May the Twelve have mercy on you, ";
    private const string EstinienTail = "because Tataru certainly won't.";
    private const string EstinienWarning = EstinienLead + EstinienTail;

    private static string EstinienBudget(BuyingSettings settings) =>
        $"The run budget ({settings.MaxSpendPerRun:N0} gil) is the only thing preventing you from eating Archon loaf " +
        "for the foreseeable future.";

    private static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }

    private const string LimitsFirst = "An imported entry with your own limits needs both a gil/unit ceiling and a " +
        "budget before it can be switched on (D-093). Tick Automatic limits instead, or set both below.";

    /// <summary>
    /// The Status column's pill (D-111): a short label coloured by what it means, with the full reason on hover.
    /// Switched off is quiet; needing limits is a warning; anything that blocks a run is red.
    /// </summary>
    private static (string Label, Tone Tone) StatusPill(string reason) => reason switch
    {
        _ when reason.StartsWith("Needs limits", StringComparison.Ordinal) => ("Needs limits", Tone.Warning),
        "Disabled." => ("Off", Tone.Neutral),
        _ when reason.StartsWith("Group \"", StringComparison.Ordinal) => ("Group off", Tone.Neutral),
        _ => (reason.Length > 28 ? reason[..28].TrimEnd() + "…" : reason.TrimEnd('.'), Tone.Danger),
    };

    /// <summary>Config reasons from Core, plus the item-sheet and combination checks the run also makes.</summary>
    private string? Status(BuyingSettings settings, BuyItem item)
    {
        if (item.Source == BuySource.CurrencyShop)
            return CurrencyStatus(settings, item) is (_, Tone.Danger or Tone.Neutral, var why) ? why : null;
        if (BuyImport.NeedsLimits(settings, item))
            return item.Enabled
                ? "Needs limits: switched on, but buys nothing until it has a ceiling and budget, or Automatic limits."
                : "Needs limits: tick Automatic limits, or set a ceiling and budget, then switch it on.";
        if (item.SkipReason() is { } reason) return reason;
        if (settings.GroupOf(item) is { Enabled: false } group) return $"Group \"{group.Name}\" is off.";
        if (plugin.Items.Get(item.ItemId) is not { IsMarketable: true } info) return "Not marketable.";
        if (item.Hq && !info.CanBeHq) return "This item has no HQ version.";
        if (merged.TryGetValue(item.Id, out var m) && m.Conflict != null) return m.Conflict + " A run refuses to start.";
        if (Effective(item).SkipReason() is { } combined) return "Combined with other entries: " + combined;
        return null;
    }

    private object? SortValue(BuyingSettings settings, BuyItem item, int column) => column switch
    {
        0 => item.Enabled, 1 => item.KeepInStock, 2 => item.Name, 3 => item.Hq ? "HQ" : "NQ", 4 => item.Quantity,
        5 => Held(item),
        6 when item.Source == BuySource.CurrencyShop => plugin.CurrencyShops.OfferOf(item)?.Costs?.FirstOrDefault()?.Amount ?? 0u,
        7 when item.Source == BuySource.CurrencyShop => plugin.CurrencyShops.OfferOf(item)?.Costs?.FirstOrDefault() is { } first
            ? (uint)Math.Min(plugin.CurrencyShops.Held(first.ItemId), uint.MaxValue) : 0u,
        8 when item.Source == BuySource.CurrencyShop => CurrencyStatus(settings, item).Label,
        6 => item.Limits == LimitMode.Manual ? item.MaxUnitPrice : AutoValue(item, true)?.Value ?? 0u,
        7 => item.Limits == LimitMode.Manual ? item.MaxSpend : AutoValue(item, false)?.Value ?? 0u,
        8 => Status(settings, item) ?? (Effective(item).Unlimited ? "Estinien mode" : "Ready"), _ => item.Name,
    };

    private void DrawEditor(BuyingSettings settings, BuyItem item)
    {
        Widgets.ItemIcon(plugin, item.ItemId, item.Hq);
        ImGui.TextUnformatted(item.Name);
        ImGui.SameLine();
        ImGui.TextDisabled($"#{item.ItemId}");
        if (Widgets.EditorButtons("Remove", out var remove)) selectedId = null;
        if (remove)
        {
            settings.Items.Remove(item);
            plugin.Decisions.Record("RemoveItem", "Removed", "Removed from buy list by user.", item.Name);
            selectedId = null;
            plugin.MarkDirty();
            return;
        }

        if (item.Source == BuySource.CurrencyShop) { DrawCurrencyEditor(settings, item); return; }

        var changed = false;
        var w = Widgets.Px(140);

        using (var t = ImRaii.Table("##buyEditor", Widgets.EditorColumns, ImGuiTableFlags.SizingStretchProp))
        {
            if (!t.Success) return;

            ImGui.TableNextColumn();
            var enabled = item.Enabled;
            var locked = BuyImport.NeedsLimits(settings, item) && !item.Enabled;
            using (ImRaii.Disabled(locked))
            {
                if (ImGui.Checkbox("Enabled", ref enabled)) { item.Enabled = enabled; changed = true; }
            }
            if (locked && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(LimitsFirst);
            var hq = item.Hq;
            if (ImGui.Checkbox("HQ only", ref hq)) { item.Hq = hq; changed = true; }
            var keep = item.KeepInStock;
            if (ImGui.Checkbox("Keep in stock", ref keep)) { item.KeepInStock = keep; changed = true; }
            Tip("On: Qty. is a shelf level and a run buys only the shortfall. Off: it buys that many every run.");
            var overshoot = item.AllowOvershoot;
            if (ImGui.Checkbox("Allow overshoot", ref overshoot)) { item.AllowOvershoot = overshoot; changed = true; }
            if (item.AllowOvershoot)
            {
                ImGui.SetNextItemWidth(w);
                changed |= Widgets.Int("Overshoot allowance (%)", item.MaxOvershootPercent,
                    v => item.MaxOvershootPercent = v, 0, 100_000);
                Tip("How far past the amount still wanted a stack may go. 100 allows at most twice what is left; " +
                    "raise it to buy whatever the cheapest big stack happens to be.");
            }
            Tip("Take a stack bigger than the amount still wanted. Without this, wanting 16 more when the smallest " +
                "stack is 20 can never be filled. The cheapest stack per unit wins, so you may end up over the " +
                "quantity; every budget, your gil and your bag space still apply.");

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Int(item.KeepInStock ? "Stock level to keep" : "Quantity per run",
                item.Quantity, v => item.Quantity = v, 1, 9999);
            var auto = item.Limits == LimitMode.Auto;
            if (ImGui.Checkbox("Automatic limits", ref auto))
            {
                item.Limits = auto ? LimitMode.Auto : LimitMode.Manual;
                changed = true;
            }
            Tip($"On: the ceiling is the median of recent sales on your data centre plus {settings.ImportMarginPercent}% " +
                "(Settings > Buying), never above a reachable NPC, and the budget covers the units still wanted. " +
                "Any value you type below caps it.\nOff: only your own values; 0 means no limit of that kind.");
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.OptionalGil(auto ? "Ceiling cap (0 = automatic only)" : "Max gil per unit (0 = no limit)",
                item.MaxUnitPrice, v => item.MaxUnitPrice = v ?? 0);

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.OptionalGil(auto ? "Budget cap (0 = automatic only)" : "Budget, tax included (0 = no limit)",
                item.MaxSpend, v => item.MaxSpend = v ?? 0);
            if (auto && AutoValue(item, true) is ({ } ceilingNow, _) && AutoValue(item, false) is ({ } budgetNow, _))
            {
                if (ImGui.SmallButton($"Use {ceilingNow:N0} / {budgetNow:N0} as my own"))
                {
                    item.Limits = LimitMode.Manual; item.MaxUnitPrice = ceilingNow; item.MaxSpend = budgetNow;
                    plugin.Decisions.Record("BuyItem", "Limits frozen",
                        $"Automatic limits copied as the entry's own: ceiling {ceilingNow:N0}, budget {budgetNow:N0}.", item.Name);
                    changed = true;
                }
                Tip("Switch to your own limits, starting from the current automatic values.");
            }
            ImGui.SetNextItemWidth(w);
            using (var combo = ImRaii.Combo("Group", GroupName(settings, item.GroupId)))
            {
                if (combo.Success)
                {
                    if (ImGui.Selectable("Ungrouped", settings.GroupOf(item) == null)) { item.GroupId = null; changed = true; }
                    foreach (var g in settings.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        using var gid = ImRaii.PushId(g.Id.ToString());
                        if (ImGui.Selectable(g.Name, item.GroupId == g.Id)) { item.GroupId = g.Id; changed = true; }
                    }
                }
            }
        }

        if (Status(settings, item) is { } skip && item.Enabled)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Danger)) ImGui.TextWrapped(skip);
        else if (Effective(item).Unlimited && item.Enabled)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning)) ImGui.TextWrapped(EstinienLead);
            ImGui.SameLine(0, 0); // Continue on the same line so the wrapped sentence reads as one.
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Danger)) ImGui.TextWrapped(EstinienTail);
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(EstinienBudget(settings));
        }
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(item.AllowOvershoot
            ? "Whole stacks, overshoot allowed: a larger stack may be taken once no fitting one is left, within the " +
              "per-unit ceiling, both budgets and your free bag slots."
            : "Whole stacks only: a listing is bought only if its full stack fits the quantity, the per-unit ceiling, " +
              "both budgets and your free bag slots.");

        if (changed) plugin.MarkDirty();
    }

    // ---------------------------------------------------------------- currency-shop entries (M20a, D-125)

    private bool searchedWithShops;

    /// <param name="Gil">What NPCs ask in gil, or null when none sells the item for gil.</param>
    /// <param name="Nearest">The gil vendor that is easiest to reach, when one can be reached at all.</param>
    private sealed record VendorPicker(ItemInfo Item, IReadOnlyList<ShopOffer> Offers, uint? Gil, VendorOffer? Nearest);
    private VendorPicker? offerPick;

    private const string HowItIsBought = "\n\nBought from the NPC only when you press Approve in the Currency shops panel. " +
        "Price scans and market runs leave this entry alone.";

    private string CostText(IReadOnlyList<CurrencyAmount> costs, bool shortNames) => string.Join(" + ", costs.Select(c =>
        $"{c.Amount:N0} {(shortNames ? plugin.CurrencyShops.ShortName(c.ItemId) : plugin.CurrencyShops.CurrencyName(c.ItemId))}"));

    private static string NpcText(ShopOffer offer) => offer.Npcs.Count == 0 ? "no NPC known"
        : string.Join("; ", offer.Npcs.Take(4).Select(n => n.Name + (n.Places.Count == 0 ? " (position not known yet)"
            : $" ({string.Join(", ", n.Places.Select(p => p.Zone + (p.HasAetheryte ? "" : ", no aetheryte")))})"))) +
          (offer.Npcs.Count > 4 ? $"; and {offer.Npcs.Count - 4} more" : "");

    private string OfferLine(ShopOffer offer) =>
        (offer.Costs is { } costs ? CostText(costs, false) : "not supported") +
        $" for {offer.Entry.ReceiveCount:N0}{(offer.Entry.Hq ? " HQ" : "")} — {offer.Entry.ShopName} — {NpcText(offer)}";

    /// <summary>
    /// Every way NPCs sell the item, gil first (D-134). The player chooses, never the plugin, and always sees the cost
    /// before an entry is added.
    /// </summary>
    private void DrawOfferPick(BuyingSettings settings, VendorPicker pick)
    {
        var (info, offers, gil, nearest) = pick;
        Widgets.ItemIcon(plugin, info.Id);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted($"{info.Name}: sold by NPCs. Choose one:");
        ImGui.SameLine();
        if (ImGui.SmallButton("Cancel")) { offerPick = null; return; }
        using var child = ImRaii.Child("##buyOfferPick",
            new Vector2(0, Math.Min(offers.Count + (gil != null ? 1 : 0), 6) * ImGui.GetFrameHeightWithSpacing() + 4), true);
        if (!child.Success) return;
        if (gil is { } price)
        {
            var places = plugin.Vendors.OffersFor(info.Id);
            var where = nearest != null ? $"{nearest.NpcName} ({nearest.Place.Zone})" +
                    (places.Count > 1 ? $", easiest to reach of {places.Count}" : "")
                : places.Count > 0 ? $"{places[0].NpcName} ({places[0].Place.Zone}), not reachable by teleport"
                : "an NPC whose position is not known yet";
            using (ImRaii.Disabled(!info.IsMarketable))
                if (ImGui.Selectable($"{price:N0} gil each — {where}")) { AddMarketEntry(settings, info); return; }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip((places.Count > 0 ? VendorList(places) + "\n\n" : "") + (!info.IsMarketable
                    ? "It is not sold on the market board, so buy it from the NPC yourself."
                    : plugin.Settings.Buying.VendorItemsOnMarket
                        ? "Adds a normal entry. Settings > Buying lets runs buy vendor items on the market board."
                        : "Adds a normal entry. Shop compares this price with the market board: when the NPC is cheaper it says " +
                          "so, and you buy it there yourself."));
        }
        for (var i = 0; i < offers.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            if (ImGui.Selectable(OfferLine(offers[i]))) { AddCurrencyEntry(settings, info, offers[i]); return; }
            if (offers[i].Unsupported is { } why) Tip(why);
        }
    }

    private void AddCurrencyEntry(BuyingSettings settings, ItemInfo info, ShopOffer offer)
    {
        var entry = offer.Entry;
        var existing = settings.Items.FirstOrDefault(i => i.Source == BuySource.CurrencyShop && i.ItemId == info.Id &&
            i.ShopId == entry.ShopId && i.ShopEntry == entry.Index && settings.GroupOf(i)?.Id == addTarget);
        if (existing == null)
        {
            // Automatic limits is only the neutral setting here: gil limits do not apply to a currency entry at all.
            existing = new BuyItem { ItemId = info.Id, Name = info.Name, Hq = entry.Hq, GroupId = addTarget,
                Source = BuySource.CurrencyShop, ShopId = entry.ShopId, ShopEntry = entry.Index, Limits = LimitMode.Auto };
            settings.Items.Add(existing);
            plugin.Decisions.Record("BuyItem", "Added from a currency shop", OfferLine(offer), info.Name);
            plugin.MarkDirty();
        }
        selectedId = existing.Id;
        selectedGroupId = null;
        offerPick = null;
        search = lastSearch = string.Empty;
        results = [];
    }

    private int CurrencyUnitsWanted(BuyItem item) =>
        item.KeepInStock ? (int)Math.Clamp(item.Quantity - Held(item), 0, int.MaxValue) : item.Quantity;

    private CurrencyNeed? Need(BuyItem item, ShopOffer offer) => offer.Costs is { } costs
        ? CurrencyNeed.For(CurrencyUnitsWanted(item), offer.Entry.ReceiveCount, costs, plugin.CurrencyShops.Held) : null;

    private void CurrencyTag(BuyItem item)
    {
        ImGui.SameLine();
        var offer = plugin.CurrencyShops.OfferOf(item);
        ImGui.TextDisabled(offer?.Npcs.FirstOrDefault()?.Name ?? "currency shop");
        if (!ImGui.IsItemHovered()) return;
        ImGui.SetTooltip(offer == null ? "A currency-shop entry. " + plugin.CurrencyShops.Status
            : $"From a currency shop: {offer.Entry.ShopName}.\n{NpcText(offer)}");
    }

    private void CostCell(BuyItem item)
    {
        var offer = plugin.CurrencyShops.OfferOf(item);
        if (offer?.Costs is not { } costs) { Widgets.Right("—"); ImGui.TextDisabled("—"); return; }
        Widgets.Number(CostText([costs[0]], true) + (costs.Count > 1 ? $" +{costs.Count - 1}" : ""));
        Tip($"One exchange costs {CostText(costs, false)} and gives {offer.Entry.ReceiveCount:N0}.\n" +
            "For a currency-shop entry this column shows the currency cost, not gil." +
            (offer.UsesScripIndex ? "\nThe scrip named here is not confirmed against a shop window yet." : ""));
    }

    private void HeldCell(BuyItem item)
    {
        var shops = plugin.CurrencyShops;
        if (shops.OfferOf(item)?.Costs is not { } costs) { Widgets.Right("—"); ImGui.TextDisabled("—"); return; }
        var limit = shops.Limit(costs[0].ItemId);
        Widgets.Number($"{shops.Held(costs[0].ItemId):N0}" + (limit > 0 ? $" / {limit:N0}" : ""));
        Tip(string.Join("\n", costs.Select(c => $"{shops.CurrencyName(c.ItemId)}: you hold {shops.Held(c.ItemId):N0}" +
                (shops.Limit(c.ItemId) is var max and > 0 ? $" of at most {max:N0}" : ""))) +
            "\nFor a currency-shop entry this column shows what you hold, not a gil budget.");
    }

    /// <summary>
    /// The pill for a currency-shop entry. Danger and Neutral mean the entry cannot be bought as it is, and are what
    /// <see cref="Status"/> reports; Warning and Success describe an entry that is in order.
    /// </summary>
    private (string Label, Tone Tone, string Why) CurrencyStatus(BuyingSettings settings, BuyItem item)
    {
        if (!item.Enabled) return ("Off", Tone.Neutral, "Disabled.");
        if (item.SkipReason() is { } reason) return StatusPill(reason) is var (label, tone) ? (label, tone, reason) : default;
        if (settings.GroupOf(item) is { Enabled: false } group) return ("Group off", Tone.Neutral, $"Group \"{group.Name}\" is off.");
        var shops = plugin.CurrencyShops;
        _ = shops.Index; // starts the background read the first time a currency entry is shown
        if (!shops.Ready) return ("Loading", Tone.Neutral, shops.Status);
        if (shops.OfferOf(item) is not { } offer)
            return ("Exchange gone", Tone.Danger, "The exchange this entry chose is no longer in the game data, or its shop now " +
                "has more than one for this item. Remove the entry and add it again.");
        if (offer.Costs is not { } costs) return ("Not supported", Tone.Danger, offer.Unsupported ?? "This exchange is not supported.");
        if (shops.Locked(offer.Entry) is { } locked) return ("Locked", Tone.Danger, locked);
        var note = (shops.AchievementNote(offer.Entry) is { } achievement ? "\n" + achievement : "") +
                   (offer.UsesScripIndex ? "\nThe scrip named here is not confirmed against a shop window yet." : "");
        var need = Need(item, offer)!;
        var cost = $"One exchange: {CostText(costs, false)} for {offer.Entry.ReceiveCount:N0}.";
        if (need.Exchanges == 0)
            return ("Stocked", Tone.Success, $"You hold {Held(item):N0} of the {item.Quantity:N0} to keep; nothing is needed. {cost}{note}");
        var total = $"{need.Exchanges:N0} exchange(s) need {CostText(need.Total, false)}.";
        if (offer.Npcs.All(n => n.Places.Count == 0))
            return ("NPC position?", Tone.Warning, $"{total} {cost}\nNo position is known for {NpcText(offer)}. Walk near the NPC " +
                $"once and I remember where it stands.{note}");
        if (need.Short.Count > 0)
            return ($"Short {need.Short[0].Amount:N0} {shops.ShortName(need.Short[0].ItemId)}", Tone.Warning,
                $"{total} You are short of {CostText(need.Short, false)}; what you hold covers {need.Affordable:N0} exchange(s). {cost}{note}");
        return ("Enough", Tone.Success, $"{total} You hold enough. {cost}{note}");
    }

    private void DrawCurrencyEditor(BuyingSettings settings, BuyItem item)
    {
        var changed = false;
        var w = Widgets.Px(140);
        var shops = plugin.CurrencyShops;
        var offer = shops.OfferOf(item);
        using (var t = ImRaii.Table("##buyCurrencyEditor", Widgets.EditorColumns, ImGuiTableFlags.SizingStretchProp))
        {
            if (!t.Success) return;
            ImGui.TableNextColumn();
            var enabled = item.Enabled;
            if (ImGui.Checkbox("Enabled", ref enabled)) { item.Enabled = enabled; changed = true; }
            var keep = item.KeepInStock;
            if (ImGui.Checkbox("Keep in stock", ref keep)) { item.KeepInStock = keep; changed = true; }
            Tip("On: Qty. is a level to hold and only the shortfall is needed. Off: that many are needed every run.");

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Int(item.KeepInStock ? "Stock level to keep" : "Quantity", item.Quantity, v => item.Quantity = v, 1, 9999);
            ImGui.SetNextItemWidth(w);
            using (var combo = ImRaii.Combo("Group", GroupName(settings, item.GroupId)))
            {
                if (combo.Success)
                {
                    if (ImGui.Selectable("Ungrouped", settings.GroupOf(item) == null)) { item.GroupId = null; changed = true; }
                    foreach (var g in settings.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        using var gid = ImRaii.PushId(g.Id.ToString());
                        if (ImGui.Selectable(g.Name, item.GroupId == g.Id)) { item.GroupId = g.Id; changed = true; }
                    }
                }
            }

            ImGui.TableNextColumn();
            // The item may be had from other shops or for other currencies: changing is the player's choice.
            var others = shops.OffersFor(item.ItemId).Where(o => o.Entry.Hq == item.Hq).ToList();
            ImGui.SetNextItemWidth(w * 2);
            using (ImRaii.Disabled(others.Count < 2))
            using (var combo = ImRaii.Combo("Exchange", offer?.Costs is { } now ? CostText(now, true) : "—"))
            {
                if (combo.Success)
                    for (var i = 0; i < others.Count; i++)
                    {
                        using var oid = ImRaii.PushId(i);
                        var entry = others[i].Entry;
                        if (!ImGui.Selectable(OfferLine(others[i]), entry.ShopId == item.ShopId && entry.Index == item.ShopEntry)) continue;
                        item.ShopId = entry.ShopId; item.ShopEntry = entry.Index; changed = true;
                        plugin.Decisions.Record("BuyItem", "Exchange changed", OfferLine(others[i]), item.Name);
                    }
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(others.Count < 2 ? "Only one currency exchange gives this item."
                    : "Which shop and currency this entry uses.");
        }

        var (label, tone, why) = CurrencyStatus(settings, item);
        using (ImRaii.PushColor(ImGuiCol.Text, tone == Tone.Danger ? Theme.Danger : tone == Tone.Warning ? Theme.Warning : Theme.Muted))
            ImGui.TextWrapped($"{label}: {why}");
        if (offer != null) ImGui.TextWrapped($"Shop: {offer.Entry.ShopName}. NPC: {NpcText(offer)}.");
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
            ImGui.TextWrapped("Currency-shop entry: bought from the NPC only when you press Approve in the Currency shops " +
                "panel. Price scans and market runs leave it alone.");
        if (changed) plugin.MarkDirty();
    }
}
