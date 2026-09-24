using System;
using Dalamud.Bindings.ImGui;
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

    public static string StrategyName(PricingStrategy s) => StrategyNames[(int)s];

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
        if (!ImGui.Combo(label, ref index, names)) return false;
        set((T)Enum.ToObject(typeof(T), index));
        return true;
    }
}
