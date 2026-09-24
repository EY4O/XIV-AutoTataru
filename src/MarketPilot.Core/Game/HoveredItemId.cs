namespace MarketPilot.Core.Game;

/// <summary>
/// Decodes Dalamud's IGameGui.HoveredItem value. Per the Dalamud 15 docs: 0 means nothing
/// hovered; values above 1,000,000 are HQ, with 1,000,000 added to the item ID.
/// </summary>
public readonly record struct HoveredItemId(uint ItemId, bool IsHq)
{
    public const ulong HqOffset = 1_000_000;

    public static HoveredItemId? Decode(ulong raw)
    {
        if (raw == 0) return null;
        if (raw > HqOffset) return new HoveredItemId((uint)(raw - HqOffset), true);
        return new HoveredItemId((uint)raw, false);
    }
}
