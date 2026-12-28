namespace MarketPilot.Core.Tasks;

/// <summary>
/// The run budget of a Shop run (M18e, D-123): the scan proposes a figure, the player may change it, and the figure the
/// player approves is the budget of that one run. It is never saved. The saved "Maximum spend per run" is only an upper
/// limit here: 0 means there is none, so the approval alone caps the run. A run without a route ("Buy here") still
/// needs a saved, nonzero budget; that rule is in the run, not here.
/// </summary>
public static class ShopApproval
{
    /// <summary>The largest headroom a proposal may add; the setting is clamped to it.</summary>
    public const int MaxHeadroomPercent = 100;

    /// <summary>
    /// The run budget a scan plans with: the saved cap, or none when no cap is saved. Each entry's own ceiling and
    /// budget still bound its fill, so with no cap the route and the tally agree and one scan is enough.
    /// </summary>
    public static uint PlanningBudget(uint savedCap) => savedCap == 0 ? uint.MaxValue : savedCap;

    /// <summary>
    /// The figure offered for approval: what finishing the list costs, plus a headroom because the live board differs
    /// from Universalis data (user decision 2026-11-28), rounded up to the next 1,000 gil and never above a saved cap.
    /// Null when the scan found nothing to buy.
    /// </summary>
    public static uint? Propose(ShoppingTally? tally, uint savedCap, int headroomPercent)
    {
        if (tally is not { Needed: > 0 }) return null;
        var percent = (ulong)Math.Clamp(headroomPercent, 0, MaxHeadroomPercent);
        // Needed is a sum of listing totals; a troll listing can make it huge, so the arithmetic stays in decimal.
        var withHeadroom = (decimal)tally.Needed * (100 + percent) / 100;
        var rounded = decimal.Ceiling(withHeadroom / 1_000) * 1_000;
        var figure = (uint)Math.Min(rounded, uint.MaxValue);
        return savedCap > 0 ? Math.Min(figure, savedCap) : figure;
    }

    /// <summary>Why this figure cannot be approved, or null when it can. The run checks it again when it starts.</summary>
    public static string? Check(uint figure, uint savedCap) =>
        figure == 0 ? "Type a run budget above 0 gil to approve."
        : savedCap > 0 && figure > savedCap
            ? $"{figure:N0} gil is over your saved limit of {savedCap:N0} gil (Settings > Buying > Maximum spend per run)."
        : null;
}
