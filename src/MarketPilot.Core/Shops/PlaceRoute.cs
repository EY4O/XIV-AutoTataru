namespace MarketPilot.Core.Shops;

/// <summary>
/// An aetheryte or an aethernet shard, with where it stands on the ground (M20c stop 2, D-129). The game data gives the
/// position as a map marker, so it has no height: distances here are flat.
/// </summary>
/// <param name="Id">The Aetheryte sheet row.</param>
/// <param name="Main">A main aetheryte, which the teleport menu can reach. A shard is reached through the aethernet only.</param>
/// <param name="Group">The aethernet the point belongs to, or 0.</param>
public sealed record AethernetPoint(uint Id, bool Main, byte Group, uint Territory, float X, float Z, string Name);

/// <summary>How to get near a place in another part of the world.</summary>
/// <param name="Teleport">The main aetheryte to teleport to: the zone's own, or the one whose aethernet has <paramref name="Shard"/>.</param>
/// <param name="Shard">The aethernet shard to go on to, or null to walk from the aetheryte.</param>
/// <param name="WalkFrom">Yalms left to walk from the arrival point, on the flat.</param>
public sealed record PlaceRoute(AethernetPoint Teleport, AethernetPoint? Shard, float WalkFrom);

public static class PlaceRoutes
{
    /// <summary>Yalms a shard must save over the walk from the zone's own aetheryte before the aethernet is used.</summary>
    public const float WorthIt = 50;

    /// <summary>
    /// The route to a place: the nearest aethernet shard of its zone when that saves a real walk, else the zone's own
    /// aetheryte. Null when the player cannot teleport near it at all.
    /// </summary>
    /// <param name="aethernet">The aethernet can be used (it goes through a companion plugin; without it, only main aetherytes count).</param>
    /// <param name="attuned">The player can teleport to this main aetheryte.</param>
    public static PlaceRoute? Choose(uint territory, float x, float z, IReadOnlyList<AethernetPoint> points, bool aethernet,
        Func<uint, bool> attuned)
    {
        float Distance(AethernetPoint p) => MathF.Sqrt((p.X - x) * (p.X - x) + (p.Z - z) * (p.Z - z));

        var main = points.Where(p => p.Main && p.Territory == territory && attuned(p.Id)).OrderBy(Distance).FirstOrDefault();
        AethernetPoint? shard = null, gateway = null;
        if (aethernet)
            foreach (var candidate in points.Where(p => !p.Main && p.Group != 0 && p.Territory == territory).OrderBy(Distance))
            {
                // A shard is only as good as the main aetheryte of its aethernet: that is where the teleport lands.
                var entry = points.FirstOrDefault(p => p.Main && p.Group == candidate.Group && attuned(p.Id));
                if (entry == null) continue;
                shard = candidate; gateway = entry;
                break;
            }
        if (shard != null && (main == null || Distance(main) - Distance(shard) >= WorthIt))
            return new(gateway!, shard, Distance(shard));
        return main == null ? null : new(main, null, Distance(main));
    }
}
