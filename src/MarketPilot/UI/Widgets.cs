using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Config;

namespace MarketPilot.UI;

/// <summary>Small ImGui helpers shared by the windows.</summary>
internal static class Widgets
{
    private static readonly string[] QualityNames = ["NQ only", "HQ only", "Any"];
    private static readonly string[] StrategyNames = ["Global default", "History band", "Ignore bulk"];
    private static readonly string[] ConcreteStrategyNames = ["History band", "Ignore bulk"];
    private static readonly string[] UndercutModeNames = ["Flat gil", "Percent"];

    public static bool Quality(string label, ItemQuality value, Action<ItemQuality> set) =>
        EnumCombo(label, value, QualityNames, set);

    public static bool Strategy(string label, PricingStrategy value, Action<PricingStrategy> set) =>
        EnumCombo(label, value, StrategyNames, set);

    /// <summary>Strategy picker without "Global default" (for the global default itself).</summary>
    public static bool ConcreteStrategy(string label, PricingStrategy value, Action<PricingStrategy> set)
    {
        var index = Math.Max(0, (int)value - 1);
        if (!ImGui.Combo(label, ref index, ConcreteStrategyNames)) return false;
        set((PricingStrategy)(index + 1));
        return true;
    }

    public static bool UndercutMode(string label, UndercutMode value, Action<UndercutMode> set) =>
        EnumCombo(label, value, UndercutModeNames, set);

    public static string QualityShort(ItemQuality q) => q switch
    {
        ItemQuality.HqOnly => "HQ",
        ItemQuality.NqOnly => "NQ",
        _ => "Any",
    };

    /// <summary>A value this build does not know, such as one saved by a newer version, reads "Unknown" (D-130).</summary>
    public static string StrategyName(PricingStrategy s) =>
        (int)s >= 0 && (int)s < StrategyNames.Length ? StrategyNames[(int)s] : "Unknown";

    /// <summary>A width or height written for the default font, at the player's own interface scale (D-132).</summary>
    public static float Px(float size) => size * ImGuiHelpers.GlobalScale;

    /// <summary>The item's own icon, as tall as a button, with the cursor left beside it. Blank while the game loads it.</summary>
    public static void ItemIcon(Plugin plugin, uint itemId, bool hq = false)
    {
        var size = new Vector2(ImGui.GetFrameHeight());
        var texture = plugin.Items.Get(itemId) is { } info
            ? Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(info.Icon, hq)).GetWrapOrDefault() : null;
        if (texture != null) ImGui.Image(texture.Handle, size); else ImGui.Dummy(size);
        ImGui.SameLine(0, Px(7));
        ImGui.AlignTextToFramePadding();
    }

    /// <summary>
    /// An item's name in a table, with its icon; the whole row lights up and answers the click, while the boxes and
    /// tooltips in its other cells keep working.
    /// </summary>
    public static bool ItemRow(Plugin plugin, uint itemId, bool hq, string name, bool selected)
    {
        ItemIcon(plugin, itemId, hq);
        // The row's shared text line would push a selectable this tall below its icon; take that offset off again.
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() - ImGui.GetStyle().FramePadding.Y);
        using var align = ImRaii.PushStyle(ImGuiStyleVar.SelectableTextAlign, new Vector2(0, 0.5f));
        return ImGui.Selectable(name.Length > 0 ? name : $"#{itemId}", selected,
            ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap, new Vector2(0, ImGui.GetFrameHeight()));
    }

    /// <summary>Lines between rows and around a table, without the vertical grid when the theme is on.</summary>
    public static ImGuiTableFlags TableLines =>
        Theme.On ? ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoBordersInBody : ImGuiTableFlags.Borders;

    /// <summary>
    /// A list table that keeps its item names readable: when the window is narrower than <paramref name="needs"/> (at
    /// normal scale), the table scrolls sideways instead of squeezing the name column away. Freeze the columns up to the
    /// name, so it stays in view.
    /// </summary>
    public static ImRaii.TableDisposable ListTable(string id, int columns, float needs)
    {
        var narrow = ImGui.GetContentRegionAvail().X < Px(needs);
        return ImRaii.Table(id, columns, ImGuiTableFlags.RowBg | TableLines | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY |
            ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.Sortable | (narrow ? ImGuiTableFlags.ScrollX : ImGuiTableFlags.None),
            Vector2.Zero, narrow ? Px(needs) : 0);
    }

    /// <summary>Stays on the line when an item this wide still fits there; otherwise it starts the next one.</summary>
    public static void SameLineIfRoom(float width)
    {
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < width) ImGui.NewLine();
    }

    /// <summary>The same, for a button with this label.</summary>
    public static void SameLineIfRoom(string button) =>
        SameLineIfRoom(ImGui.CalcTextSize(button).X + ImGui.GetStyle().FramePadding.X * 2);

    /// <summary>An editor's fields side by side: three columns, or two when the window is too narrow for their labels.</summary>
    public static int EditorColumns => ImGui.GetContentRegionAvail().X < Px(960) ? 2 : 3;

    /// <summary>
    /// The height for a list with an editor card under it (null: no editor): what the card leaves free, but never less
    /// than a few rows. When both do not fit, the tab scrolls instead of the list shrinking away.
    /// </summary>
    public static float HeightAbove(string? editorCard)
    {
        var free = ImGui.GetContentRegionAvail().Y;
        if (editorCard != null) free -= (Theme.CardHeight(editorCard) ?? Px(200)) + ImGui.GetStyle().ItemSpacing.Y * 2;
        return Math.Max(free, ImGui.GetFrameHeightWithSpacing() * 6);
    }

    /// <summary>
    /// Brings an editor that was just opened into view when the tab is long enough to scroll. Called after its card is
    /// drawn, for a few frames, because the card's height is only known once it has been drawn.
    /// </summary>
    public sealed class Reveal
    {
        private Guid? shown;
        private int frames;

        public void After(Guid? selected)
        {
            if (selected != shown) { shown = selected; frames = selected == null ? 0 : 6; }
            if (frames == 0) return;
            frames--;
            ImGui.SetScrollHereY(1f);
        }
    }

    /// <summary>Close and a red remove button at the right end of an editor's title line; returns true for Close.</summary>
    public static bool EditorButtons(string removeLabel, out bool remove)
    {
        var style = ImGui.GetStyle();
        var width = ImGui.CalcTextSize("Close").X + ImGui.CalcTextSize(removeLabel).X + style.FramePadding.X * 4 + style.ItemSpacing.X;
        ImGui.SameLine();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - width));
        var close = ImGui.Button("Close##editor");
        ImGui.SameLine();
        remove = Theme.DangerButton(removeLabel + "##editor");
        return close;
    }

    /// <summary>Moves the cursor so that <paramref name="text"/> ends at the cell's right edge, where figures line up.</summary>
    public static void Right(string text) =>
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X));

    /// <summary>A figure at the right edge of its cell.</summary>
    public static void Number(string text) { Right(text); ImGui.TextUnformatted(text); }

    /// <summary>Checkbox bound to a property; returns true if changed.</summary>
    public static bool Bool(string label, bool value, Action<bool> set)
    {
        var v = value;
        if (!ImGui.Checkbox(label, ref v)) return false;
        set(v);
        return true;
    }

    /// <summary>Int field bound to a property; returns true if changed.</summary>
    public static bool Int(string label, int value, Action<int> set, int min = int.MinValue, int max = int.MaxValue)
    {
        var v = value;
        if (!ImGui.InputInt(label, ref v)) return false;
        set(Math.Clamp(v, min, max));
        return true;
    }

    /// <summary>Optional gil field: 0 means unset (null).</summary>
    public static bool OptionalGil(string label, uint? value, Action<uint?> set)
    {
        var v = (int)Math.Min(value ?? 0, int.MaxValue);
        if (!ImGui.InputInt(label, ref v)) return false;
        set(v <= 0 ? null : (uint)v);
        return true;
    }

    public static bool Decimal(string label, decimal value, Action<decimal> set)
    {
        var v = (float)value;
        if (!ImGui.InputFloat(label, ref v, 0, 0, "%.2f")) return false;
        set(Math.Round((decimal)v, 2));
        return true;
    }

    private static bool EnumCombo<T>(string label, T value, string[] names, Action<T> set) where T : struct, Enum
    {
        var index = Convert.ToInt32(value);
        if (index < 0 || index >= names.Length) index = -1; // nothing selected, rather than reading past the names
        if (!ImGui.Combo(label, ref index, names)) return false;
        set((T)Enum.ToObject(typeof(T), index));
        return true;
    }
}
