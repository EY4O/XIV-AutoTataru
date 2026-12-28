using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Config;
using MarketPilot.Game;

namespace MarketPilot.UI;

/// <summary>Global/character sell lists: search-to-add, table, and per-item editor.</summary>
public sealed class SellListTab(Plugin plugin)
{
    private bool characterScope;
    private string search = string.Empty;
    private string lastSearch = string.Empty;
    private string filter = string.Empty;
    private IReadOnlyList<ItemInfo> results = [];
    private Guid? selectedId;
    private readonly Widgets.Reveal reveal = new();

    private const string EditorId = "##sellEditorCard";

    /// <summary>An empty Min price is worked out by the run, not a reason to skip (D-122).</summary>
    private bool Automatic => plugin.Settings.Selling.AutomaticMinPrice;

    public void Select(Guid id, bool characterList)
    {
        characterScope = characterList;
        selectedId = id;
        filter = string.Empty;
    }

    public void Draw()
    {
        var character = plugin.CurrentCharacter;
        if (character == null) characterScope = false;

        DrawScopeSelector(character);
        var list = plugin.ListFor(characterScope);

        DrawAddRow();
        ImGui.SetNextItemWidth(Widgets.Px(340));
        ImGui.InputTextWithHint("##sellFilter", "Filter list: name, item ID, quality or status", ref filter, 128);

        var selected = list.FirstOrDefault(i => i.Id == selectedId);
        using (var child = ImRaii.Child("##sellTable", new Vector2(0, Widgets.HeightAbove(selected == null ? null : EditorId))))
        {
            if (child.Success) DrawTable(list);
        }
        if (selected != null)
            using (Theme.Card(EditorId, Tone.Accent)) DrawEditor(list, selected);
        reveal.After(selected?.Id);
    }

    private void DrawScopeSelector((ulong ContentId, string Name)? character)
    {
        if (ImGui.RadioButton("Global list", !characterScope)) characterScope = false;
        ImGui.SameLine();
        using (ImRaii.Disabled(character == null))
        {
            var label = character is { } c ? $"Character list ({c.Name})" : "Character list (log in first)";
            if (ImGui.RadioButton(label, characterScope)) characterScope = true;
        }

        ImGui.SameLine(0, Widgets.Px(24));
        var toCharacter = plugin.Configuration.HoverAddsToCharacterList;
        if (ImGui.Checkbox("Hotkey adds to character list", ref toCharacter))
        {
            plugin.Configuration.HoverAddsToCharacterList = toCharacter;
            plugin.MarkDirty();
        }
    }

    private void DrawAddRow()
    {
        ImGui.SetNextItemWidth(Widgets.Px(340));
        ImGui.InputTextWithHint("##addSearch", "Add item: type a name or item ID", ref search, 100);
        if (search != lastSearch)
        {
            lastSearch = search;
            results = plugin.Items.Search(search);
        }

        const string hint = "or hover an item and press the hotkey / type /taru add";
        Widgets.SameLineIfRoom(ImGui.CalcTextSize(hint).X);
        ImGui.TextDisabled(hint);

        if (results.Count == 0) return;
        using var child = ImRaii.Child("##searchResults", new Vector2(0, Math.Min(results.Count, 6) * ImGui.GetFrameHeightWithSpacing() + 4), true);
        if (!child.Success) return;
        foreach (var r in results)
        {
            using var id = ImRaii.PushId((int)r.Id);
            var label = r.IsMarketable ? $"{r.Name}  (#{r.Id})" : $"{r.Name}  (#{r.Id}, not marketable)";
            using (ImRaii.Disabled(!r.IsMarketable))
            {
                Widgets.ItemIcon(plugin, r.Id);
                if (ImGui.Selectable(label))
                {
                    plugin.AddItem(r.Id, false, characterScope, "Manual search");
                    search = lastSearch = string.Empty;
                    results = [];
                    return;
                }
            }
        }
    }

    private void DrawTable(List<SellItem> list)
    {
        if (list.Count == 0)
        {
            Theme.Empty(FontAwesomeIcon.Tags, characterScope ? "Nothing on this character's list yet" : "Nothing to sell yet",
                "Search above, or right-click an item in your bags and choose \"AutoTataru: Add to sell list\".");
            return;
        }

        using var table = Widgets.ListTable("##sellRows", 11, 960);
        if (!table.Success) return;

        ImGui.TableSetupScrollFreeze(2, 1);
        ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(30));
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Q", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(36));
        ImGui.TableSetupColumn("Prio", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultSort, Widgets.Px(48));
        ImGui.TableSetupColumn("Listings", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(64));
        ImGui.TableSetupColumn("Stack", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(52));
        ImGui.TableSetupColumn("Reserve", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(64));
        ImGui.TableSetupColumn("Min", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(92));
        ImGui.TableSetupColumn("Max", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(78));
        ImGui.TableSetupColumn("Strategy", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(100));
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(118));
        ImGui.TableHeadersRow();

        var rows = list.Where(i => filter.Length == 0 ||
            $"{i.ItemName} {i.ItemId} {Widgets.QualityShort(i.Quality)} {Widgets.StrategyName(i.Strategy)} {i.SkipReason(Automatic) ?? "Ready"}"
                .Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.Priority).ThenBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase).ToList();
        var sort = ImGui.TableGetSortSpecs();
        if (!sort.IsNull && sort.SpecsCount > 0)
        {
            var column = sort.Specs.ColumnIndex;
            var descending = sort.Specs.SortDirection == ImGuiSortDirection.Descending;
            var comparer = Comparer<object?>.Create((a, b) => a == null ? (b == null ? 0 : -1) : b == null ? 1 :
                a is string text ? StringComparer.OrdinalIgnoreCase.Compare(text, b.ToString()) : ((IComparable)a).CompareTo(b));
            rows = (descending ? rows.OrderByDescending(i => SortValue(i, column), comparer) :
                rows.OrderBy(i => SortValue(i, column), comparer)).ToList();
            sort.SpecsDirty = false;
        }
        foreach (var item in rows)
        {
            using var id = ImRaii.PushId(item.Id.ToString());
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            var enabled = item.Enabled;
            if (ImGui.Checkbox("##on", ref enabled))
            {
                item.Enabled = enabled;
                plugin.MarkDirty();
            }

            ImGui.TableNextColumn();
            using var quiet = ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, !item.Enabled);
            if (Widgets.ItemRow(plugin, item.ItemId, item.Quality == ItemQuality.HqOnly, item.ItemName, selectedId == item.Id))
                selectedId = selectedId == item.Id ? null : item.Id;

            ImGui.TableNextColumn(); ImGui.Text(Widgets.QualityShort(item.Quality));
            ImGui.TableNextColumn(); Widgets.Number(item.Priority.ToString("N0"));
            ImGui.TableNextColumn(); Widgets.Number(item.MaxListings.ToString("N0"));
            ImGui.TableNextColumn(); Widgets.Number(item.ListingStackSize.ToString("N0"));
            ImGui.TableNextColumn(); Widgets.Number(item.Reserve.ToString("N0"));
            ImGui.TableNextColumn(); MinCell(item);
            ImGui.TableNextColumn(); Widgets.Number(item.MaxPrice?.ToString("N0") ?? "—");
            ImGui.TableNextColumn(); ImGui.Text(Widgets.StrategyName(item.Strategy));
            ImGui.TableNextColumn();
            var skip = item.SkipReason(Automatic);
            var (label, tone) = StatusPill(skip);
            Theme.Pill(label, tone);
            if (skip != null) Tip(skip);
        }
    }

    /// <summary>The Status column's pill, like the Buy List's: a short label coloured by meaning, the full reason on hover.</summary>
    private static (string Label, Tone Tone) StatusPill(string? skip) => skip switch
    {
        null => ("Ready", Tone.Success),
        "Disabled." => ("Off", Tone.Neutral),
        _ when skip.StartsWith("No min price", StringComparison.Ordinal) => ("Needs a price", Tone.Warning),
        _ when skip.StartsWith("Invalid settings", StringComparison.Ordinal) => ("Check settings", Tone.Danger),
        _ => ("Skipped", Tone.Danger),
    };

    /// <summary>
    /// The typed minimum, or what the automatic one last came to (D-122). An Any entry prices each quality by itself:
    /// the NQ floor is shown when there is one, otherwise the HQ floor.
    /// </summary>
    private void MinCell(SellItem item)
    {
        if (item.MinPrice is { } typed) { Widgets.Number(typed.ToString("N0")); return; }
        if (!Automatic) { Widgets.Number("—"); return; }
        var last = item.Quality == ItemQuality.HqOnly ? plugin.AutoFloors.Get(item.ItemId, true)
            : plugin.AutoFloors.Get(item.ItemId, false) ??
              (item.Quality == ItemQuality.Any ? plugin.AutoFloors.Get(item.ItemId, true) : null);
        switch (last)
        {
            case null:
                Widgets.Right("Auto"); ImGui.TextDisabled("Auto");
                Tip("Automatic minimum price: worked out from recent sales each time a sell run compares this item. " +
                    "Type a minimum price to fix it yourself.");
                break;
            case { Floor: { } floor }:
                Widgets.Number($"Auto {floor:N0}");
                Tip($"Automatic minimum price from the last comparison, {Ago(last.At)} ({last.Reason}). " +
                    "Every run works it out again. Type a minimum price to fix it yourself.");
                break;
            default:
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Warning)) Widgets.Number("Auto: none");
                Tip($"{last.Reason}\nFrom the last comparison, {Ago(last.At)}.");
                break;
        }
    }

    private static string Ago(DateTimeOffset at)
    {
        var age = DateTimeOffset.UtcNow - at;
        return age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{age.TotalMinutes:N0} min ago"
            : $"{age.TotalHours:N0} h ago";
    }

    private static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }

    private object? SortValue(SellItem item, int column) => column switch
    {
        0 => item.Enabled, 1 => item.ItemName, 2 => Widgets.QualityShort(item.Quality),
        3 => item.Priority, 4 => item.MaxListings, 5 => item.ListingStackSize, 6 => item.Reserve,
        7 => item.MinPrice, 8 => item.MaxPrice, 9 => Widgets.StrategyName(item.Strategy),
        10 => item.SkipReason(Automatic) ?? "Ready", _ => item.Priority,
    };

    private void DrawEditor(List<SellItem> list, SellItem item)
    {
        Widgets.ItemIcon(plugin, item.ItemId, item.Quality == ItemQuality.HqOnly);
        ImGui.TextUnformatted(item.ItemName);
        ImGui.SameLine();
        ImGui.TextDisabled($"#{item.ItemId}");
        if (Widgets.EditorButtons("Remove", out var remove)) selectedId = null;
        if (remove)
        {
            list.Remove(item);
            plugin.Decisions.Record("RemoveItem", "Removed", "Removed from sell list by user.", item.ItemName);
            selectedId = null;
            plugin.MarkDirty();
            return;
        }

        var changed = false;
        var w = Widgets.Px(140);

        using (var t = ImRaii.Table("##editor", Widgets.EditorColumns, ImGuiTableFlags.SizingStretchProp))
        {
            if (!t.Success) return;

            ImGui.TableNextColumn();
            var enabled = item.Enabled;
            if (ImGui.Checkbox("Enabled", ref enabled)) { item.Enabled = enabled; changed = true; }
            var temp = item.Temporary;
            if (ImGui.Checkbox("Temporary (remove after sold)", ref temp)) { item.Temporary = temp; changed = true; }
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Quality("Quality", item.Quality, v => item.Quality = v);
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Int("Priority (0 = first)", item.Priority, v => item.Priority = v, 0, 999);

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Int("Number of listings", item.MaxListings, v => item.MaxListings = v, 1, 200);
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Int("Stack size (max 99)", item.ListingStackSize, v => item.StackSize = v, 1, SellItem.MaxMarketStack);
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Int("Reserve (keep)", item.Reserve, v => item.Reserve = v, 0, 999_999);

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.OptionalGil(Automatic ? "Min price (0 = automatic)###minPrice" : "Min price (0 = unset)###minPrice",
                item.MinPrice, v => item.MinPrice = v);
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.OptionalGil("Max price (0 = none)", item.MaxPrice, v => item.MaxPrice = v);
            ImGui.SetNextItemWidth(w);
            changed |= Widgets.Strategy("Strategy", item.Strategy, v => item.Strategy = v);

            var overrideUndercut = item.UndercutOverride != null;
            if (ImGui.Checkbox("Override undercut", ref overrideUndercut))
            {
                item.UndercutOverride = overrideUndercut ? plugin.Settings.Selling.DefaultUndercut.Clone() : null;
                changed = true;
            }
            if (item.UndercutOverride is { } u)
            {
                ImGui.SetNextItemWidth(w);
                changed |= Widgets.UndercutMode("Undercut mode", u.Mode, v => u.Mode = v);
                ImGui.SetNextItemWidth(w);
                changed |= Widgets.Decimal("Undercut amount", u.Amount, v => u.Amount = v);
            }
        }

        foreach (var error in item.Validate())
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Danger)) ImGui.TextWrapped(error);
        if (item.MinPrice != null) { if (changed) plugin.MarkDirty(); return; }
        using (ImRaii.PushColor(ImGuiCol.Text, Automatic ? Theme.Muted : Theme.Warning))
            ImGui.TextWrapped(Automatic
                ? "No minimum typed: each run works one out from recent sales. Type one here to fix it yourself."
                : "This item has no min price, so it will be skipped (and logged) until you set one.");

        if (changed) plugin.MarkDirty();
    }
}
