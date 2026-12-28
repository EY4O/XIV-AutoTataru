namespace MarketPilot.UI;

/// <summary>
/// Plugins that pair with AutoTataru. Status comes from Dalamud's own installed-plugin list; AutoTataru never
/// installs, changes or inspects another plugin (its "Get it" button opens Dalamud's own windows, D-133), and nothing here is required for selling on your own world.
/// </summary>
internal static class CompanionPlugins
{
    /// <param name="InternalName">Dalamud internal name, matched case-insensitively.</param>
    /// <param name="Needed">The AutoTataru feature that cannot run without it, if any.</param>
    /// <param name="Repository">The author's plugin list, from their own readme; null when Dalamud's own list has it.</param>
    internal sealed record Companion(string InternalName, string Name, string Role, string? Needed = null, string? Repository = null);

    public static readonly Companion[] All =
    [
        new("AutoRetainer", "AutoRetainer",
            "Retainer automation: ventures, entrusting and the retainer loop. AutoTataru can sell at the end of each retainer it processes.",
            "Settings > Automation > Sell during AutoRetainer", "https://love.puni.sh/ment.json"),
        new("Lifestream", "Lifestream",
            "World travel. AutoTataru asks it to hop between your data centre's worlds during a buy run, then to return home.",
            "Buy List > Shop, for a route that travels", "https://github.com/NightmareXIV/MyDalamudPlugins/raw/main/pluginmaster.json"),
        new("vnavmesh", "vnavmesh",
            "Pathfinding and movement. AutoTataru asks it to walk to a nearby market board after arriving on a world.",
            "Buy List > Shop, for a route that travels", "https://puni.sh/api/repository/veyn"),
        new("YesAlready", "YesAlready",
            "Confirms routine game dialogs. Optional: AutoTataru advances retainer dialogue itself and does not rely on it.",
            Repository: "https://love.puni.sh/ment.json"),
        new("PriceInsight", "Price Insight",
            "Shows market prices in item tooltips — useful when choosing minimum prices and buying ceilings by hand."),
        new("AllaganMarket", "Allagan Market",
            "Independent retainer sale and inventory tracking. Its compact sale list inspired ours (ideas only, AGPL-3.0)."),
    ];
}
