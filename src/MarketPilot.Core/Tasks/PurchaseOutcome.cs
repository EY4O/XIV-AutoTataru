namespace MarketPilot.Core.Tasks;

public enum PurchaseVerdict
{
    /// <summary>Not settled yet: look again.</summary>
    Waiting,

    /// <summary>The bags and the gil changed by exactly this purchase.</summary>
    Bought,

    /// <summary>The game answered with an error, and neither the bags nor the gil changed.</summary>
    Refused,

    /// <summary>Out of time without proof either way. The run must halt and retry nothing.</summary>
    Unknown,
}

/// <summary>What a confirmed purchase should do, and what was held just before the click.</summary>
public sealed record PurchaseExpectation(uint Quantity, ulong Total, uint CountBefore, uint GilBefore);

/// <summary>
/// Decides what became of a purchase after "Yes" (D-131). Only two things end the wait well: the exact change in bags
/// and gil, or the game's own error for this item with nothing changed. Everything else runs out of time as Unknown,
/// and an unknown purchase is never retried.
/// </summary>
public static class PurchaseOutcome
{
    /// <summary>The client's own counters may lag the click for a moment.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);

    /// <summary>After an error answer, how long nothing may change before the purchase counts as not made.</summary>
    public static readonly TimeSpan RefusalSettle = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    /// <param name="held">Units and gil held now, or null while the inventory is busy and cannot be trusted.</param>
    /// <param name="sinceRefusal">Time since the game answered this purchase with an error, or null when it has not.</param>
    public static PurchaseVerdict Judge(PurchaseExpectation expected, (uint Count, uint Gil)? held, TimeSpan sinceSubmit,
        TimeSpan? sinceRefusal)
    {
        if (held is { } now && sinceSubmit >= Settle)
        {
            if (now.Count == (ulong)expected.CountBefore + expected.Quantity && now.Gil + expected.Total == expected.GilBefore)
                return PurchaseVerdict.Bought;
            if (sinceRefusal >= RefusalSettle && now.Count == expected.CountBefore && now.Gil == expected.GilBefore)
                return PurchaseVerdict.Refused;
        }
        return sinceSubmit > Limit ? PurchaseVerdict.Unknown : PurchaseVerdict.Waiting;
    }
}
