namespace MarketPilot.Core.Config;

/// <summary>Which quality of an item a sell entry applies to.</summary>
public enum ItemQuality
{
    NqOnly = 0,
    HqOnly = 1,
    Any = 2,
}

public enum UndercutMode
{
    /// <summary>Subtract a flat gil amount from the competing price.</summary>
    Flat = 0,
    /// <summary>Subtract a percentage of the competing price.</summary>
    Percent = 1,
}

public enum PricingStrategy
{
    /// <summary>Use <see cref="SellingSettings.DefaultStrategy"/>.</summary>
    GlobalDefault = 0,
    /// <summary>Undercut the lowest listing, clamped to a median ± k·MAD band of recent sales.</summary>
    HistoryBand = 1,
    /// <summary>Like HistoryBand, but ignores competing listings far larger than our stack size.</summary>
    IgnoreBulk = 2,
}
