using System.Linq;
using Dalamud.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace MarketPilot.Game;

/// <summary>
/// Where the player is, for any world and data centre (M15). Names come from the English sheets, which Universalis
/// and the stored records use whatever the client language. Reads <c>IPlayerState</c>: game thread only.
/// </summary>
public static class Worlds
{
    public static uint Home => Plugin.PlayerState.HomeWorld.RowId;
    public static uint Current => Plugin.PlayerState.CurrentWorld.RowId;

    /// <summary>On the home world, the only place retainers can be called and items listed.</summary>
    public static bool AtHome => Home != 0 && Current == Home;

    public static string HomeName => Name(Home);
    public static string CurrentName => Name(Current);

    /// <summary>The data centre of the world the player stands on: what scans, limits and routes price against.</summary>
    public static string DataCentre => DataCentreId(Current) is var id and not 0 &&
        Plugin.DataManager.GetExcelSheet<WorldDCGroupType>(ClientLanguage.English).GetRowOrDefault(id) is { } row
            ? row.Name.ExtractText() : "";

    /// <summary>
    /// On another data centre by Data Center Travel. Buying stays on the world the player is on; routes and selling wait
    /// until they are home (user decision 2026-09-23).
    /// </summary>
    public static bool Visiting => Current != 0 && Home != 0 && DataCentreId(Current) != DataCentreId(Home);

    /// <summary>The public worlds of the data centre the player is on; empty when logged out.</summary>
    public static World[] DataCentreWorlds()
    {
        var id = DataCentreId(Current);
        return id == 0 ? [] : Sheet.Where(w => w.IsPublic && w.DataCenter.RowId == id).ToArray();
    }

    public static string Name(uint world) => world == 0 ? ""
        : Sheet.GetRowOrDefault(world) is { } row ? row.Name.ExtractText() : "#" + world;

    private static uint DataCentreId(uint world) => Sheet.GetRowOrDefault(world)?.DataCenter.RowId ?? 0;

    private static ExcelSheet<World> Sheet => Plugin.DataManager.GetExcelSheet<World>(ClientLanguage.English);
}
