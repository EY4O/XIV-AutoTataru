using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Config;
using MarketPilot.Core.Import;
using MarketPilot.Core.Tasks;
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
        ImGui.Separator();
        ImGui.SetNextItemWidth(340);
        ImGui.InputTextWithHint("##buyFilter", "Filter list: name, item ID, quality, group or status", ref filter, 128);
        ImGui.SameLine();
        DrawNewGroup(settings);

        // Size the editor from the font so its last line ("Whole stacks only…") is never cut off, and give the
        // warning its two extra lines when one is showing.
        var selectedItem = settings.Items.FirstOrDefault(i => i.Id == selectedId);
        var selectedGroup = selectedItem == null ? settings.Groups.FirstOrDefault(g => g.Id == selectedGroupId) : null;
        var editorHeight = selectedItem != null
            ? ImGui.GetFrameHeightWithSpacing() * 5 + ImGui.GetTextLineHeightWithSpacing() *
              (selectedItem.Enabled && (selectedItem.Unlimited || Status(settings, selectedItem) != null) ? 6 : 3)
            : selectedGroup != null ? ImGui.GetFrameHeightWithSpacing() * 4 + ImGui.GetTextLineHeightWithSpacing() * 2
            : 0f;
        using (var child = ImRaii.Child("##buyTable", new Vector2(0, -editorHeight - 4)))
        {
            if (child.Success) DrawTable(settings);
        }

        if (selectedItem != null)
        {
            ImGui.Separator();
            DrawEditor(settings, selectedItem);
        }
        else if (selectedGroup != null)
        {
            ImGui.Separator();
            DrawGroupEditor(settings, selectedGroup);
        }
    }

    private void DrawNewGroup(BuyingSettings settings)
    {
        ImGui.SetNextItemWidth(180);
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
        ImGui.SameLine();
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
        // The label says what the run will do (user request 2026-09-24): with world visits on, a plain run visits every
        // ticked world of this data centre in order (BuyRun); otherwise, and while visiting, it buys here only.
        var ticked = settings.CrossWorld && !Worlds.Visiting
            ? Worlds.DataCentreWorlds().Count(w => settings.Worlds.Contains(w.RowId) && w.RowId != Worlds.Current) : 0;
        using (ImRaii.Disabled(!settings.Enabled))
        {
            if (ImGui.Button(ticked > 0 ? "Buy on ticked worlds###buyNow" : "Buy here###buyNow")) plugin.Buying.Start();
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!settings.Enabled ? "Buying is off. Turn it on in Settings > Buying."
                : Worlds.Visiting ? "Buys on this world, straight from the live board. You're visiting another data centre, " +
                                    "so I stay here until you're home."
                : ticked > 0
                    ? $"Buys here, then visits the {ticked} other world(s) ticked in Settings > Buying, in order, whatever " +
                      "the prices. Skips the price scan; to go only where it's cheapest, Scan prices and approve the route."
                : plugin.Shopping.RouteUsable && plugin.Shopping.Route is { } ready && ready.Travels
                    ? "Buys here only, straight from the live board, ignoring the scan. To follow the cheaper route " +
                      "below, use Approve route and run."
                    : "Buys here, straight from the live board: no price scan needed. Open the board first, or turn on " +
                      "world visits to let me walk to it.");
        ImGui.SameLine();
        if (Theme.DangerButton("STOP##buy")) plugin.EmergencyStop("Buy tab stop");
        ImGui.SameLine();
        ImGui.TextDisabled("|");
        ImGui.SameLine();
        using (ImRaii.Disabled(plugin.Shopping.Running))
        {
            // The accent marks the next step (user request 2026-09-24, D-111): Scan prices until a route can be approved,
            // then "Approve route and run" alone. A stale or empty route makes scanning the next step again.
            var scanNext = !plugin.Shopping.RouteUsable;
            if (scanNext ? Theme.PrimaryButton("Scan prices") : ImGui.Button("Scan prices")) plugin.Shopping.Start();
        }
        Tip("Ask Universalis where each enabled entry is cheapest across your data centre. Reads prices only: nothing travels, " +
            "nothing is bought, and the live board still decides every purchase.");
        ImGui.SameLine();
        if (ImGui.Button("Buying settings")) plugin.ToggleConfigUi();
        ImGui.SameLine();
        ImGui.TextDisabled(settings.Enabled
            ? $"Budget {settings.MaxSpendPerRun:N0} gil/run{(ticked > 0 ? $", here then {ticked} ticked world(s)" : ", this world")}"
            : "Buying is off");
        Tip("Scan prices to see what finishing the list would cost, with a button to set the run budget to match.");

        ImGui.TextWrapped($"{plugin.Buying.Status} | Reserved spend: {plugin.Buying.Spent:N0} gil");
        if (plugin.Buying.CleanupPending && ImGui.Button("Retry travel stop")) plugin.Buying.Stop();
        DrawScan();
        ImGui.Separator();
    }

    private void DrawAddRow(BuyingSettings settings)
    {
        ImGui.SetNextItemWidth(320);
        ImGui.InputTextWithHint("##buyAddSearch", "Add item: type a name or item ID", ref search, 100);
        if (search != lastSearch)
        {
            lastSearch = search;
            results = plugin.Items.Search(search);
        }
        if (settings.Groups.Count > 0)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(180);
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
        ImGui.SameLine();
        ImGui.TextDisabled("whole stacks only; caps and travel are in Settings > Buying");

        if (results.Count == 0) return;
        using var child = ImRaii.Child("##buySearchResults",
            new Vector2(0, Math.Min(results.Count, 6) * ImGui.GetFrameHeightWithSpacing() + 4), true);
        if (!child.Success) return;
        foreach (var r in results)
        {
            using var id = ImRaii.PushId((int)r.Id);
            var label = r.IsMarketable ? $"{r.Name}  (#{r.Id})" : $"{r.Name}  (#{r.Id}, not marketable)";
            using (ImRaii.Disabled(!r.IsMarketable))
            {
                if (ImGui.Selectable(label))
                {
                    // One NQ entry per item in each group; other groups may ask for the same item (D-086).
                    if (!settings.Items.Any(i => i.ItemId == r.Id && !i.Hq && settings.GroupOf(i)?.Id == addTarget))
                    {
                        var item = new BuyItem { ItemId = r.Id, Name = r.Name, GroupId = addTarget, Limits = LimitMode.Auto };
                        settings.Items.Add(item);
                        selectedId = item.Id; // Open the editor: quantity and stock mode are worth a look.
                        plugin.MarkDirty();
                    }
                    search = lastSearch = string.Empty;
                    results = [];
                    return;
                }
            }
        }
    }

    private void DrawTable(BuyingSettings settings)
    {
        if (settings.Items.Count == 0 && settings.Groups.Count == 0)
        {
            ImGui.TextDisabled("No items yet. Search above to add one, then set its price ceiling and budget.");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable |
                                      ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Sortable;
        using var table = ImRaii.Table("##buyList", 9, flags);
        if (!table.Success) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, 28);
        ImGui.TableSetupColumn("Stock", ImGuiTableColumnFlags.WidthFixed, 40);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.DefaultSort);
        ImGui.TableSetupColumn("Q", ImGuiTableColumnFlags.WidthFixed, 32);
        ImGui.TableSetupColumn("Qty.", ImGuiTableColumnFlags.WidthFixed, 48);
        ImGui.TableSetupColumn("Holding", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("Max Gil / Unit", ImGuiTableColumnFlags.WidthFixed, 96);
        ImGui.TableSetupColumn("Budget", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthStretch);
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
        var label = $"{group?.Name ?? "Ungrouped"}  ({count:N0} entr{(count == 1 ? "y" : "ies")})" +
                    (group is { Enabled: false } ? "  — off" : "");
        bool open;
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, group is { Enabled: false }))
            open = ImGui.TreeNodeEx("##group", ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.SpanAvailWidth, label);
        if (ImGui.IsItemClicked() && filter.Length == 0) { if (!collapsed.Remove(key)) collapsed.Add(key); }
        if (group == null) return open;

        for (var column = 3; column < 8; column++) ImGui.TableNextColumn();
        ImGui.TableNextColumn();
        if (ImGui.SmallButton("Edit group")) { selectedGroupId = group.Id; selectedId = null; confirmRemove = false; }
        if (group.Source != "Manual")
        {
            ImGui.SameLine();
            ImGui.TextDisabled(group.Source);
            if (group.ImportedAt is { } at) Tip($"Imported {at.ToLocalTime():yyyy-MM-dd HH:mm}.");
        }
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
            if (indent) ImGui.Indent();
            if (ImGui.Selectable(item.Name.Length > 0 ? item.Name : $"#{item.ItemId}", selectedId == item.Id))
            { selectedId = selectedId == item.Id ? null : item.Id; selectedGroupId = null; }
            if (indent) ImGui.Unindent();
            VendorTag(item);

            ImGui.TableNextColumn(); ImGui.Text(item.Hq ? "HQ" : "NQ");
            ImGui.TableNextColumn(); ImGui.Text(item.Quantity.ToString("N0"));

            ImGui.TableNextColumn(); Holding(item);
            ImGui.TableNextColumn(); LimitCell(item, ceiling: true);
            ImGui.TableNextColumn(); LimitCell(item, ceiling: false);

            ImGui.TableNextColumn();
            var skip = Status(settings, item);
            if (skip != null)
            {
                var (label, tone) = StatusPill(skip);
                Theme.Pill(label, tone);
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
        var lines = offers.Take(8).Select(o => $"{o.NpcName} — {o.Place.Zone}" +
            (o.Place.HasAetheryte ? "" : " (no aetheryte in this zone)") + (o.Learned ? " (seen in game)" : "") +
            $", {o.Price:N0} gil");
        ImGui.SetTooltip($"Sold by {offers.Count} NPC placement(s) for gil:\n" + string.Join("\n", lines) +
            (offers.Count > 8 ? $"\n…and {offers.Count - 8} more." : "") +
            "\n\nThe price is the item's standard vendor price. " + (plugin.Settings.Buying.VendorItemsOnMarket
                ? "Settings > Buying lets runs buy vendor items on the market board, so this is information only."
                : "Runs never pay the board more than a reachable NPC, and Scan prices leaves cheaper-from-NPC items " +
                  "for you to buy there. Settings > Buying can let the board buy them instead."));
    }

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
        ImGui.Text($"Group: {group.Name}");
        ImGui.SameLine();
        if (ImGui.SmallButton("Close")) { selectedGroupId = null; confirmRemove = false; }
        ImGui.SameLine();
        if (!confirmRemove)
        {
            if (ImGui.SmallButton("Remove group")) confirmRemove = true;
            Tip("Removes the group and every entry in it. Move entries you want to keep to another group first.");
        }
        else
        {
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning))
                ImGui.Text($"Remove \"{group.Name}\" and its {count:N0} entr{(count == 1 ? "y" : "ies")}?");
            ImGui.SameLine();
            if (Theme.DangerSmallButton("Yes, remove"))
            {
                settings.Items.RemoveAll(i => i.GroupId == group.Id);
                settings.Groups.Remove(group);
                plugin.Decisions.Record("BuyGroup", "Removed", $"Group \"{group.Name}\" and its {count:N0} entries removed by user.");
                selectedGroupId = null; confirmRemove = false;
                plugin.MarkDirty();
                return;
            }
            ImGui.SameLine();
            if (ImGui.SmallButton("Cancel")) confirmRemove = false;
        }

        var name = group.Name;
        ImGui.SetNextItemWidth(240);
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

    /// <summary>Where Universalis says each entry is cheapest. Advisory: the live board decides every purchase.</summary>
    private void DrawScan()
    {
        var scanner = plugin.Shopping;
        if (!scanner.Attempted) return;
        using var node = ImRaii.TreeNode($"Cheapest worlds — {scanner.Status}###buyScan", ImGuiTreeNodeFlags.DefaultOpen);
        if (!node.Success) return;
        if (scanner.Results.Count == 0) return;
        DrawRoute(scanner);
        DrawVendorPicks(scanner);

        using var table = ImRaii.Table("##buyScanTable", 7, ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders |
            ImGuiTableFlags.SizingStretchProp);
        if (!table.Success) return;
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Wanted", ImGuiTableColumnFlags.WidthFixed, 56);
        ImGui.TableSetupColumn("Cheapest world", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("Units", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("Est. total", ImGuiTableColumnFlags.WidthFixed, 84);
        ImGui.TableSetupColumn("Saving vs here", ImGuiTableColumnFlags.WidthFixed, 96);
        ImGui.TableSetupColumn("Data age", ImGuiTableColumnFlags.WidthFixed, 74);
        ImGui.TableHeadersRow();

        foreach (var row in scanner.Results)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.Text(row.Item.Name);
            ImGui.TableNextColumn(); ImGui.Text(row.Scan.Wanted.ToString("N0"));
            if (row.Vendor is { } npc)
            {
                ImGui.TableNextColumn();
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success)) ImGui.Text("NPC " + npc.Offer.NpcName);
                Tip($"{npc.Reason}\nLeft out of the route: buy it from {npc.Offer.NpcName} in {npc.Offer.Place.Zone} " +
                    "yourself.");
                ImGui.TableNextColumn(); ImGui.Text(npc.Units.ToString("N0"));
                ImGui.TableNextColumn(); ImGui.Text(npc.Total.ToString("N0"));
                Tip($"{npc.Offer.Price:N0} gil each, no market tax; the teleport fee is extra.");
                ImGui.TableNextColumn();
                if (npc.Saving is { } s and > 0)
                    using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success)) ImGui.Text(s.ToString("N0"));
                else ImGui.TextDisabled("—");
                ImGui.TableNextColumn(); ImGui.Text(Age(row.Age));
                continue;
            }
            if (row.Scan.Best is not { } best)
            {
                ImGui.TableNextColumn();
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.Text(row.Scan.Note ?? "—");
                ImGui.TableNextColumn(); ImGui.Text("—");
                ImGui.TableNextColumn(); ImGui.Text("—");
                ImGui.TableNextColumn(); ImGui.Text("—");
                ImGui.TableNextColumn(); ImGui.Text(Age(row.Age));
                continue;
            }
            var here = best.WorldId == row.Scan.Home?.WorldId;
            ImGui.TableNextColumn();
            using (ImRaii.PushColor(ImGuiCol.Text, here ? ImGuiColors.DalamudWhite : Theme.Success))
                ImGui.Text(here ? row.BestWorld + " (here)" : row.BestWorld);
            ImGui.TableNextColumn();
            ImGui.Text(best.Units.ToString("N0"));
            if (best.Units != row.Scan.Wanted) Tip($"{best.Units:N0} units in whole stacks against {row.Scan.Wanted:N0} wanted.");
            ImGui.TableNextColumn(); ImGui.Text(best.Total.ToString("N0"));
            Tip($"About {best.UnitCost:N0} gil per unit including an estimated {ShoppingScan.EstimatedTax:P0} tax.");
            ImGui.TableNextColumn();
            if (row.Scan.Saving is { } saving && saving > 0)
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success)) ImGui.Text(saving.ToString("N0"));
            else ImGui.TextDisabled("—");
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
        ImGui.TextWrapped("Route: " + scanner.Describe(route));
        if (route.Skipped.Count > 0)
            Tip("A world is skipped when its total saving is under Settings > Buying > minimum saving per world.");
        // Lifestream chooses the arrival city; a board must be known there before a route can reach one.
        var arrival = plugin.Configuration.ArrivalTerritory is var known and not 0 ? known : Plugin.ClientState.TerritoryType;
        var located = plugin.Configuration.BoardSpots.Count > 0;
        if (route.Travels && located && !plugin.Configuration.BoardSpots.ContainsKey(arrival))
            ImGui.TextDisabled($"Arrivals land in territory {arrival}, where no board is known: each stop will " +
                "teleport to a city that has one, at the usual fee.");
        if (route.Travels && !located)
        {
            using var yellow = ImRaii.PushColor(ImGuiCol.Text, Theme.Warning);
            ImGui.TextWrapped("! No market board has been located yet, so an arrival would have nowhere to go. " +
                "Stand at any city's board and run a buy from the Buy List once; the run can then teleport there itself.");
        }
        var stale = !scanner.RouteUsable;
        var busy = plugin.Buying.Running || plugin.RunActive;
        using (ImRaii.Disabled(stale || busy || !plugin.Settings.Buying.Enabled || (route.Travels && !located)))
        {
            if (Theme.PrimaryButton(route.Travels ? "Approve route and run" : "Run here")) plugin.Buying.Start(route);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(stale ? $"These prices are over {MarketPilot.Tasks.ShoppingScanner.RouteLifetime.TotalMinutes:N0} minutes old; scan again."
                : busy ? "Another run is active."
                : !plugin.Settings.Buying.Enabled ? "Buying is off. Turn it on in Settings > Buying."
                : route.Travels && !located ? "No board located in this city yet; arrivals would have nothing to walk to."
                : route.Travels
                    ? "Runs the whole route unattended: travel and buy at each stop" +
                      (plugin.Settings.Buying.ReturnHome ? ", then return home" : "") + ". STOP halts it at any point."
                    : "Buys here; no travel is needed for this plan.");
        ImGui.SameLine();
        ImGui.TextDisabled($"About {route.EstimatedSpend:N0} gil, {route.SavingSummary()}");
        DrawTally(scanner, busy);
    }

    /// <summary>
    /// What finishing the list costs against the run budget, with one click to match it (user request 2026-09-24,
    /// D-119). The route's figure stops at the run budget, so it cannot answer "how much do I need?" by itself.
    /// </summary>
    private void DrawTally(MarketPilot.Tasks.ShoppingScanner scanner, bool busy)
    {
        if (scanner.Tally is not { Needed: > 0 } tally) return;
        var settings = plugin.Settings.Buying;
        var budget = settings.MaxSpendPerRun;
        var covered = budget >= tally.Needed;
        using (ImRaii.PushColor(ImGuiCol.Text, covered ? Theme.Success : Theme.Warning))
            ImGui.TextUnformatted(covered
                ? $"To finish the list: about {tally.Needed:N0} gil. Your {budget:N0} run budget covers it."
                : $"To finish the list: about {tally.Needed:N0} gil, more than your {budget:N0} run budget.");
        Tip("Every route entry bought in full on its route world, within its own ceiling and budget, with an estimated " +
            $"{ShoppingScan.EstimatedTax:P0} tax. Items cheaper from an NPC are left out: you buy those yourself. Prices " +
            "move, so the live board decides every purchase.");
        if (!covered)
        {
            var suggested = tally.SuggestedBudget;
            ImGui.SameLine();
            using (ImRaii.Disabled(busy))
            {
                if (ImGui.Button($"Set run budget to {suggested:N0}"))
                {
                    plugin.Decisions.Record("Buy", "Run budget set", $"{budget:N0} -> {suggested:N0} gil, the last price " +
                        "scan's estimate to finish the Buy List on its route, rounded up to the next 1,000.");
                    settings.MaxSpendPerRun = suggested;
                    plugin.MarkDirty();
                }
            }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(busy ? "Wait for the active run to end."
                    : "Sets Settings > Buying > Most I may spend in one run. It still caps every run, so check the " +
                      "number first. Scan prices again afterwards to plan the route with it.");
        }
        if (tally.Short.Count > 0)
            ImGui.TextDisabled($"Even then, whole stacks within their limits won't finish {string.Join(", ", tally.Short)}.");
        if (scanner.ScannedBudget != budget)
            ImGui.TextDisabled($"This route was planned with a {scanner.ScannedBudget:N0} run budget. Scan prices again to plan " +
                $"with {budget:N0}.");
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
            new Vector2(100 * ImGuiHelpers.GlobalScale, ImGui.GetTextLineHeight()), $"{held:N0} / {item.Quantity:N0}");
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
        if (value > 0) { ImGui.Text(value.ToString("N0")); return; }
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning)) ImGui.Text("No limit");
        Tip($"No cap on {what}: this entry pays whatever the market asks, up to the run budget.");
    }

    /// <summary>The ceiling or budget as a run would use it: the typed value, or the automatic one (D-094).</summary>
    private (uint? Value, string Reason)? AutoValue(BuyItem item, bool ceiling)
    {
        if (plugin.AutoLimitBook.Get(item.ItemId, item.Hq) is not { } entry) return null;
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
        var at = plugin.AutoLimitBook.Get(item.ItemId, item.Hq)?.At;
        switch (AutoValue(item, ceiling))
        {
            case null:
                ImGui.TextDisabled("Auto");
                Tip("Worked out from recent sales on your data centre when you Scan prices or start a run.");
                break;
            case ({ } value, var reason):
                ImGui.Text($"Auto {value:N0}");
                Tip($"{reason}\n{(ceiling ? "" : "Budget: that ceiling for the units still wanted, tax included. ")}" +
                    $"Worked out {Ago(at!.Value)}; a run works it out again if older than 20 minutes." +
                    ((ceiling ? item.MaxUnitPrice : item.MaxSpend) > 0 ? " Your typed cap applies." : ""));
                break;
            case (null, var reason):
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.AccentText)) ImGui.Text("Auto: none");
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

    /// <summary>Config reasons from Core, plus the item-sheet and combination checks <see cref="BuyRun"/> also makes.</summary>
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

    private string? Status(BuyingSettings settings, BuyItem item)
    {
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
        6 => item.Limits == LimitMode.Manual ? item.MaxUnitPrice : AutoValue(item, true)?.Value ?? 0u,
        7 => item.Limits == LimitMode.Manual ? item.MaxSpend : AutoValue(item, false)?.Value ?? 0u,
        8 => Status(settings, item) ?? (Effective(item).Unlimited ? "Estinien mode" : "Ready"), _ => item.Name,
    };

    private void DrawEditor(BuyingSettings settings, BuyItem item)
    {
        ImGui.Text($"Editing: {item.Name} (#{item.ItemId})");
        ImGui.SameLine();
        if (ImGui.SmallButton("Close")) selectedId = null;
        ImGui.SameLine();
        if (Theme.DangerSmallButton("Remove"))
        {
            settings.Items.Remove(item);
            plugin.Decisions.Record("RemoveItem", "Removed", "Removed from buy list by user.", item.Name);
            selectedId = null;
            plugin.MarkDirty();
            return;
        }

        var changed = false;
        const float w = 140;

        using (var t = ImRaii.Table("##buyEditor", 3, ImGuiTableFlags.SizingStretchProp))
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

        if (Status(settings, item) is { } skip && item.Enabled) ImGui.TextWrapped($"! {skip}");
        else if (Effective(item).Unlimited && item.Enabled)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning)) ImGui.TextWrapped(EstinienLead);
            ImGui.SameLine(0, 0); // Continue on the same line so the wrapped sentence reads as one.
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Danger)) ImGui.TextWrapped(EstinienTail);
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(EstinienBudget(settings));
        }
        ImGui.TextDisabled(item.AllowOvershoot
            ? "Whole stacks, overshoot allowed: a larger stack may be taken once no fitting one is left, within the " +
              "per-unit ceiling, both budgets and your free bag slots."
            : "Whole stacks only: a listing is bought only if its full stack fits the quantity, the per-unit ceiling, " +
              "both budgets and your free bag slots.");

        if (changed) plugin.MarkDirty();
    }
}
