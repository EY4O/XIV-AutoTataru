namespace MarketPilot.Core.Tasks;

/// <summary>
/// Whether a scanned route may still be approved (D-130). Prices go stale, and one approval is for one run: once a run
/// has started on a route, that route is used up, so a second click cannot buy the whole list again.
/// </summary>
/// <param name="limitsNow">The price limits in the settings now; null leaves them out of the decision.</param>
public sealed class RouteOffer(Func<DateTimeOffset>? clock = null, Func<RouteLimits>? limitsNow = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);

    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);

    public DateTimeOffset? ScannedAt { get; private set; }

    /// <summary>A run has started on this route.</summary>
    public bool Used { get; private set; }

    /// <summary>The scan is young enough for its figures to be trusted, whether or not its route has been used.</summary>
    public bool Fresh => ScannedAt is { } at && now() - at < Lifetime;

    /// <summary>The limits the route was planned with; null when they were not noted.</summary>
    private RouteLimits? limits;

    /// <summary>A price limit has changed since the scan, so the route may no longer be worth travelling (D-135).</summary>
    public bool LimitsChanged => limits != null && limitsNow != null && !limits.StillHold(limitsNow());

    public bool Usable => Refusal == null;

    public void Offer(RouteLimits? plannedWith = null) { limits = plannedWith; ScannedAt = now(); Used = false; }
    public void Use() => Used = true;
    public void Withdraw() { ScannedAt = null; Used = false; }

    /// <summary>Why the route cannot be approved now, or null when it can.</summary>
    public string? Refusal => ScannedAt == null ? "Press Shop first."
        : Used ? "This route has been used: one approval is for one run. Press Shop for a new one."
        : !Fresh ? $"These prices are over {Lifetime.TotalMinutes:N0} minutes old; press Shop again."
        : LimitsChanged ? "Your price limits changed after this scan. Press Shop again for a route that fits them."
        : null;
}
