namespace MarketPilot.UI;

/// <summary>
/// Plugins that pair with AutoTataru. Status comes from Dalamud's own installed-plugin list; AutoTataru never
/// installs, changes or inspects another plugin, and nothing here is required for selling on your own world.
/// </summary>
internal static class CompanionPlugins
{
    /// <param name="InternalName">Dalamud internal name, matched case-insensitively.</param>
    /// <param name="Needed">The AutoTataru feature that cannot run without it, if any.</param>
    internal sealed record Companion(string InternalName, string Name, string Role, string? Needed = null);

    public static readonly Companion[] All =
    [
        new("AutoRetainer", "AutoRetainer",
            "Retainer automation: ventures, entrusting and the retainer loop. AutoTataru can sell at the end of each retainer it processes.",
            "Settings > Automation > Sell during AutoRetainer"),
        new("Lifestream", "Lifestream",
            "World travel. AutoTataru asks it to hop between your data centre's worlds during a buy run, then to return home.",
            "Settings > Buying > Visit selected worlds"),
        new("vnavmesh", "vnavmesh",
            "Pathfinding and movement. AutoTataru asks it to walk to a nearby market board after arriving on a world.",
            "Settings > Buying > Visit selected worlds"),
        new("YesAlready", "YesAlready",
            "Confirms routine game dialogs. Optional: AutoTataru advances retainer dialogue itself and does not rely on it."),
        new("PriceInsight", "Price Insight",
            "Shows market prices in item tooltips — useful when choosing minimum prices and buying ceilings by hand."),
        new("AllaganMarket", "Allagan Market",
            "Independent retainer sale and inventory tracking. Its compact sale list inspired ours (ideas only, AGPL-3.0)."),
    ];
}
