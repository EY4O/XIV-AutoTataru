using MarketPilot.Core.Shops;
using Xunit;

namespace MarketPilot.Core.Tests;

/// <summary>
/// The route to an NPC in another zone (M20c stop 2, D-129). The points are the ones the installed game data gives for
/// Solution Nine (territory 1186, aethernet 15) and Limsa Lominsa, read 2026-11-28; Zircon stands at (-187.7, -30.9).
/// </summary>
public class PlaceRouteTests
{
    private const uint SolutionNine = 1186, LowerDecks = 129, UpperDecks = 128;

    private static readonly AethernetPoint Plaza = new(217, true, 15, SolutionNine, 0, 0, "Solution Nine Aetheryte Plaza");
    private static readonly AethernetPoint NexusArcade = new(235, false, 15, SolutionNine, -160.0f, 21.7f, "Nexus Arcade");
    private static readonly AethernetPoint Resolution = new(234, false, 15, SolutionNine, -32.2f, -345.6f, "Resolution");
    private static readonly AethernetPoint[] City = [Plaza, NexusArcade, Resolution];

    [Fact]
    public void AShardThatSavesARealWalkIsUsed()
    {
        var route = PlaceRoutes.Choose(SolutionNine, -187.7f, -30.9f, City, true, _ => true);
        Assert.Equal(Plaza, route!.Teleport);
        Assert.Equal(NexusArcade, route.Shard);
        Assert.InRange(route.WalkFrom, 59, 60); // against 190 from the plaza
    }

    [Fact]
    public void WithoutTheAethernetTheRunWalksFromTheAetheryte()
    {
        var route = PlaceRoutes.Choose(SolutionNine, -187.7f, -30.9f, City, false, _ => true);
        Assert.Equal(Plaza, route!.Teleport);
        Assert.Null(route.Shard);
        Assert.InRange(route.WalkFrom, 190, 191);
    }

    [Fact]
    public void AShardThatSavesLittleIsNotWorthAStop()
    {
        // 30 yalms from the plaza; the nearest shard would save nothing.
        var route = PlaceRoutes.Choose(SolutionNine, -30, 0, City, true, _ => true);
        Assert.Null(route!.Shard);
        Assert.Equal(Plaza, route.Teleport);
    }

    [Fact]
    public void AZoneWithNoAetheryteIsReachedThroughTheAethernetOfItsCity()
    {
        var lower = new AethernetPoint(8, true, 1, LowerDecks, -84, 113, "Limsa Lominsa Aetheryte Plaza");
        var aftcastle = new AethernetPoint(41, false, 1, UpperDecks, 16, -111, "The Aftcastle");
        var route = PlaceRoutes.Choose(UpperDecks, 20, -100, [lower, aftcastle], true, _ => true);
        Assert.Equal(lower, route!.Teleport);
        Assert.Equal(aftcastle, route.Shard);

        // The same place cannot be reached without the aethernet: its zone has no aetheryte of its own.
        Assert.Null(PlaceRoutes.Choose(UpperDecks, 20, -100, [lower, aftcastle], false, _ => true));
    }

    [Fact]
    public void AnAetheryteThePlayerIsNotAttunedToGivesNoRoute()
    {
        Assert.Null(PlaceRoutes.Choose(SolutionNine, -187.7f, -30.9f, City, true, _ => false));
        Assert.Null(PlaceRoutes.Choose(999, 0, 0, City, true, _ => true));
    }
}
