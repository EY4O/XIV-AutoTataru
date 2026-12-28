using System.Collections.Concurrent;
using MarketPilot.Core.Config;

namespace MarketPilot.Core.Tasks;

/// <summary>
/// What an automatic ceiling was worked out from (D-130). The same item on another data centre, with another margin or
/// with another NPC price has another ceiling, so a saved one is used again only when all three are the same.
/// </summary>
public sealed record LimitBasis(string DataCentre, int MarginPercent, uint? NpcPrice);

/// <summary>
/// What the "cheapest stack within limits" figures of a price scan were worked out from (D-130): the automatic
/// ceiling's basis, and the entry's own way of setting its limits and typed ceiling.
/// </summary>
public sealed record ScanBasis(LimitBasis Limits, LimitMode Mode, uint TypedCeiling)
{
    public static ScanBasis Of(BuyItem item, LimitBasis limits) => new(limits, item.Limits, item.MaxUnitPrice);
}

/// <summary>
/// The latest automatic ceiling per item and quality (D-094), with its reason, time and basis. The price scan writes it
/// from a background task, so it is concurrent. Runs reuse a fresh value and the Buy List displays it. Budgets are not
/// kept: they depend on how many units are still wanted, which only the caller knows.
/// </summary>
public sealed class AutoLimitBook(Func<DateTimeOffset>? clock = null)
{
    public sealed record Entry(uint? Ceiling, string Reason, DateTimeOffset At, LimitBasis Basis);

    /// <summary>A price older than this is fetched again before a run relies on it, matching the route's lifetime.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(20);

    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<(uint, bool), Entry> entries = new();

    public void Record(uint itemId, bool hq, uint? ceiling, string reason, LimitBasis basis) =>
        entries[(itemId, hq)] = new(ceiling, reason, now(), basis);

    /// <summary>For display: the last value for this data centre and margin, however old. Another one's is not shown.</summary>
    public Entry? Get(uint itemId, bool hq, string dataCentre, int marginPercent) =>
        entries.TryGetValue((itemId, hq), out var entry) && entry.Basis.DataCentre == dataCentre &&
        entry.Basis.MarginPercent == marginPercent ? entry : null;

    /// <summary>For a run: a young value worked out from exactly this basis, or null to ask for the price again.</summary>
    public Entry? GetFresh(uint itemId, bool hq, LimitBasis basis) =>
        entries.TryGetValue((itemId, hq), out var entry) && entry.Basis == basis && now() - entry.At < Fresh ? entry : null;
}
