using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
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
        ImGui.Separator();
        ImGui.SetNextItemWidth(340);
        ImGui.InputTextWithHint("##sellFilter", "Filter list: name, item ID, quality or status", ref filter, 128);

        var editorHeight = selectedId != null && list.Any(i => i.Id == selectedId) ? 230f : 0f;
        using (var child = ImRaii.Child("##sellTable", new Vector2(0, -editorHeight - 4)))
        {
            if (child.Success) DrawTable(list);
        }

        var selected = list.FirstOrDefault(i => i.Id == selectedId);
        if (selected != null)
        {
            ImGui.Separator();
            DrawEditor(list, selected);
        }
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

        ImGui.SameLine();
        ImGui.TextDisabled("|");
        ImGui.SameLine();
        var toCharacter = plugin.Configuration.HoverAddsToCharacterList;
        if (ImGui.Checkbox("Hotkey adds to character list", ref toCharacter))
        {
            plugin.Configuration.HoverAddsToCharacterList = toCharacter;
            plugin.MarkDirty();
        }
    }

    private void DrawAddRow()
    {
        ImGui.SetNextItemWidth(320);
        ImGui.InputTextWithHint("##addSearch", "Add item: type a name or item ID", ref search, 100);
        if (search != lastSearch)
        {
            lastSearch = search;
            results = plugin.Items.Search(search);
        }

        ImGui.SameLine();
        ImGui.TextDisabled("or hover an item and press the hotkey / type /taru add");

        if (results.Count == 0) return;
        using var child = ImRaii.Child("##searchResults", new Vector2(0, Math.Min(results.Count, 6) * ImGui.GetFrameHeightWithSpacing() + 4), true);
        if (!child.Success) return;
        foreach (var r in results)
        {
            using var id = ImRaii.PushId((int)r.Id);
            var label = r.IsMarketable ? $"{r.Name}  (#{r.Id})" : $"{r.Name}  (#{r.Id}, not marketable)";
            using (ImRaii.Disabled(!r.IsMarketable))
            {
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
            ImGui.TextDisabled("No items yet. Search above or hover an item and use the add hotkey.");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable |
                                      ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Sortable;
        using var table = ImRaii.Table("##sellList", 11, flags);
        if (!table.Success) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("On", ImGuiTableColumnFlags.WidthFixed, 28);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Q", ImGuiTableColumnFlags.WidthFixed, 32);
        ImGui.TableSetupColumn("Prio", ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.DefaultSort, 36);
        ImGui.TableSetupColumn("Listings", ImGuiTableColumnFlags.WidthFixed, 56);
        ImGui.TableSetupColumn("Stack", ImGuiTableColumnFlags.WidthFixed, 44);
        ImGui.TableSetupColumn("Reserve", ImGuiTableColumnFlags.WidthFixed, 54);
        ImGui.TableSetupColumn("Min", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Max", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Strategy", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        var rows = list.Where(i => filter.Length == 0 ||
            $"{i.ItemName} {i.ItemId} {Widgets.QualityShort(i.Quality)} {Widgets.StrategyName(i.Strategy)} {i.SkipReason() ?? "Ready"}"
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
            if (ImGui.Selectable(item.ItemName.Length > 0 ? item.ItemName : $"#{item.ItemId}", selectedId == item.Id))
                selectedId = selectedId == item.Id ? null : item.Id;

            ImGui.TableNextColumn(); ImGui.Text(Widgets.QualityShort(item.Quality));
            ImGui.TableNextColumn(); ImGui.Text(item.Priority.ToString());
            ImGui.TableNextColumn(); ImGui.Text(item.MaxListings.ToString());
            ImGui.TableNextColumn(); ImGui.Text(item.ListingStackSize.ToString());
            ImGui.TableNextColumn(); ImGui.Text(item.Reserve.ToString());
            ImGui.TableNextColumn(); ImGui.Text(item.MinPrice?.ToString("N0") ?? "—");
            ImGui.TableNextColumn(); ImGui.Text(item.MaxPrice?.ToString("N0") ?? "—");
            ImGui.TableNextColumn(); ImGui.Text(Widgets.StrategyName(item.Strategy));
            ImGui.TableNextColumn();
            var skip = item.SkipReason();
            if (skip == null) ImGui.Text("Ready");
            else
            {
                ImGui.TextDisabled(skip.Length > 40 ? skip[..40] + "…" : skip);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(skip);
            }
        }
    }

    private static object? SortValue(SellItem item, int column) => column switch
    {
        0 => item.Enabled, 1 => item.ItemName, 2 => Widgets.QualityShort(item.Quality),
        3 => item.Priority, 4 => item.MaxListings, 5 => item.ListingStackSize, 6 => item.Reserve,
        7 => item.MinPrice, 8 => item.MaxPrice, 9 => Widgets.StrategyName(item.Strategy),
        10 => item.SkipReason() ?? "Ready", _ => item.Priority,
    };

    private void DrawEditor(List<SellItem> list, SellItem item)
    {
        ImGui.Text($"Editing: {item.ItemName} (#{item.ItemId})");
        ImGui.SameLine();
        if (ImGui.SmallButton("Close")) selectedId = null;
        ImGui.SameLine();
        if (Theme.DangerSmallButton("Remove"))
        {
            list.Remove(item);
            plugin.Decisions.Record("RemoveItem", "Removed", "Removed from sell list by user.", item.ItemName);
            selectedId = null;
            plugin.MarkDirty();
            return;
        }

        var changed = false;
        const float w = 140;

        using (var t = ImRaii.Table("##editor", 3, ImGuiTableFlags.SizingStretchProp))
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
            changed |= Widgets.OptionalGil("Min price (0 = unset)", item.MinPrice, v => item.MinPrice = v);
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
            ImGui.TextWrapped($"! {error}");
        if (item.MinPrice == null)
            ImGui.TextWrapped("This item has no min price, so it will be skipped (and logged) until you set one.");

        if (changed) plugin.MarkDirty();
    }
}
