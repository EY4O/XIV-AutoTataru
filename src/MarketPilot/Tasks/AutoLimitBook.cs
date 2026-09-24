using System;
using System.Collections.Concurrent;

namespace MarketPilot.Tasks;

/// <summary>
/// The latest automatic ceiling per item and quality (D-094), with its reason and time. The price scan writes it from
/// a background task, so it is concurrent. Runs reuse a fresh value and the Buy List displays it. Budgets are not
/// kept: they depend on how many units are still wanted, which only the caller knows.
/// </summary>
public sealed class AutoLimitBook
{
    public sealed record Entry(uint? Ceiling, string Reason, DateTimeOffset At);

    /// <summary>A price older than this is fetched again before a run relies on it, matching the route's lifetime.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(20);

    private readonly ConcurrentDictionary<(uint, bool), Entry> entries = new();

    public void Record(uint itemId, bool hq, uint? ceiling, string reason) =>
        entries[(itemId, hq)] = new(ceiling, reason, DateTimeOffset.UtcNow);

    public Entry? Get(uint itemId, bool hq) => entries.TryGetValue((itemId, hq), out var entry) ? entry : null;

    public Entry? GetFresh(uint itemId, bool hq) =>
        Get(itemId, hq) is { } entry && DateTimeOffset.UtcNow - entry.At < Fresh ? entry : null;
}
