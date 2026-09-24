using System.Collections.Generic;
using System.Linq;
using MarketPilot.Core.Game;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Game;

/// <summary>
/// Items listed on a retainer but missing from the Sell List are added disabled, with a chat notice (D-045). Adding waits
/// until nothing runs: any Sell List change trips a run's settings guard. Each character/item/quality is offered once.
/// </summary>
public sealed class ListingDiscovery(Plugin plugin)
{
    private readonly Dictionary<(ulong Character, uint Item, bool Hq), string> pending = [];

    private static string Key(ulong character, uint item, bool hq) => $"{character}:{item}:{(hq ? "HQ" : "NQ")}";

    /// <summary>Called for every captured snapshot (about once a second while a market is open); cheap.</summary>
    public void Observe(RetainerSnapshot snapshot)
    {
        if (snapshot.CharacterId == 0) return;
        var entries = plugin.Settings.EffectiveSellList(snapshot.CharacterId);
        foreach (var listing in snapshot.Listings)
        {
            if (SellingPlan.Match(entries, listing.ItemId, listing.Hq) != null ||
                plugin.Configuration.OfferedDiscoveries.Contains(Key(snapshot.CharacterId, listing.ItemId, listing.Hq))) continue;
            pending.TryAdd((snapshot.CharacterId, listing.ItemId, listing.Hq), snapshot.Retainer);
        }
    }

    public void Update()
    {
        if (pending.Count == 0 || plugin.RunActive || plugin.CurrentCharacter is not { } character) return;
        foreach (var ((owner, item, hq), retainer) in pending.ToArray())
        {
            pending.Remove((owner, item, hq));
            // Re-check at apply time: the user may have added it, or switched character.
            if (owner != character.ContentId ||
                SellingPlan.Match(plugin.Settings.EffectiveSellList(owner), item, hq) != null ||
                !plugin.Configuration.OfferedDiscoveries.Add(Key(owner, item, hq))) continue;
            plugin.AddDiscovered(item, hq, retainer);
        }
    }
}
