using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using MarketPilot.Core.Config;

namespace MarketPilot;

/// <summary>Dalamud-persisted wrapper around the Dalamud-free Core settings model.</summary>
[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    /// <summary>
    /// 2 added Buy List groups (D-086); older files load with every entry ungrouped. 3 added automatic limits (D-094);
    /// older entries load as Manual. 4 added the automatic minimum price (D-122): no data changes, only a one-time
    /// notice of how many Sell List entries it now prices. 5 added currency-shop entries (D-125): no data changes; an
    /// entry saved before it has no source and loads as a market-board entry.
    /// </summary>
    public const int CurrentVersion = 5;

    public int Version { get; set; } = CurrentVersion;

    public MarketPilotSettings Settings { get; set; } = new();

    /// <summary>UI preference: hover-add puts items on the character list instead of the global list.</summary>
    public bool HoverAddsToCharacterList { get; set; }

    /// <summary>UI preference: quick-action bar above the native retainer list. Outside Settings so toggling never stops a run.</summary>
    public bool ShowRetainerToolbar { get; set; } = true;

    /// <summary>
    /// The AutoTataru theme (D-111), on by default. Off leaves every window in Dalamud's own styling. Outside Settings,
    /// like every look-only preference, so changing it never stops a run.
    /// </summary>
    public bool UseTheme { get; set; } = true;

    /// <summary>The theme's accent colour (D-111): gil gold unless the player picks another.</summary>
    public MarketPilot.UI.AccentChoice Accent { get; set; } = MarketPilot.UI.AccentChoice.GilGold;

    /// <summary>The player's own accent as 0xRRGGBB, used when <see cref="Accent"/> is Custom.</summary>
    public uint CustomAccent { get; set; } = 0xE0A63A;

    /// <summary>
    /// Last confirmed MarketPilot list/reprice per retainer market slot ("retainerId:slot"). Drives Minutes between
    /// reprices across plugin reloads (D-041). Outside Settings so recording never trips a run's settings guard.
    /// </summary>
    public Dictionary<string, ListingStamp> ListingStamps { get; set; } = [];

    /// <summary>
    /// The zone a world visit actually lands in, learned on arrival (D-080). Lifestream teleports to its own
    /// configured city, so this is not necessarily the zone the run started from.
    /// </summary>
    public uint ArrivalTerritory { get; set; }

    /// <summary>
    /// Where a market board stood in each territory, learned when we opened one (D-077). A world visit keeps you in
    /// the same city, so the spot found at home leads to the same board on any other world.
    /// </summary>
    public Dictionary<uint, BoardSpot> BoardSpots { get; set; } = [];

    /// <summary>
    /// Where vendor NPCs were seen, keyed "npc:territory" (D-091). The Level sheet places only some vendors; the rest
    /// are learned as the player passes them. Outside Settings so learning never trips a run's settings guard.
    /// </summary>
    public Dictionary<string, VendorSpot> VendorSpots { get; set; } = [];

    /// <summary>Welcome guide, checklist and tab tips progress (M14, D-102). Outside Settings: never trips a run guard.</summary>
    public MarketPilot.Core.Onboarding.OnboardingState Onboarding { get; set; } = new();

    /// <summary>
    /// Days of sale history to keep; 0 keeps everything (D-109). Outside Settings so changing it never trips a run's
    /// guard: it only decides what the Sale History tab keeps.
    /// </summary>
    public int SaleHistoryDays { get; set; }

    /// <summary>
    /// Enabled Sell List entries that had no minimum price when the automatic minimum arrived (D-122). Above 0 until
    /// the player has been told once in chat. Outside Settings: telling them never trips a run's guard.
    /// </summary>
    public int AutomaticMinimumNotice { get; set; }

    /// <summary>"character:item:NQ|HQ" already auto-added once (D-045); never offered again, even if you delete it.</summary>
    public HashSet<string> OfferedDiscoveries { get; set; } = [];

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}

/// <summary>What MarketPilot confirmed in one market slot, and when.</summary>
[Serializable]
/// <summary>A market board's position in a territory, as observed when one was opened there.</summary>
public sealed class BoardSpot
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public DateTimeOffset SeenAt { get; set; }
}

/// <summary>A vendor NPC's position in a territory, as seen in the object table.</summary>
public sealed class VendorSpot
{
    public uint NpcId { get; set; }
    public uint Territory { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public DateTimeOffset SeenAt { get; set; }
}

public sealed class ListingStamp
{
    public uint ItemId { get; set; }
    public bool Hq { get; set; }
    public int Quantity { get; set; }
    public ulong Price { get; set; }
    public DateTimeOffset At { get; set; }
}
