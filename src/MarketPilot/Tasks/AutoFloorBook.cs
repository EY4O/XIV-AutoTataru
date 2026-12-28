using System;
using System.Collections.Generic;

namespace MarketPilot.Tasks;

/// <summary>
/// The latest automatic minimum price per item and quality (D-122), with what set it and when. Display only: the Sell
/// List and the Retainers tab show it, and every run works its floors out again from its own comparison. Written and
/// read on the framework thread, and not saved.
/// </summary>
public sealed class AutoFloorBook
{
    /// <param name="Floor">The floor in gil per unit, or null when the run could not work one out.</param>
    /// <param name="Reason">What set the floor, or why there is none.</param>
    public sealed record Entry(uint? Floor, string Reason, DateTimeOffset At);

    private readonly Dictionary<(uint, bool), Entry> entries = [];

    public void Record(uint itemId, bool hq, uint? floor, string reason) =>
        entries[(itemId, hq)] = new(floor, reason, DateTimeOffset.UtcNow);

    public Entry? Get(uint itemId, bool hq) => entries.GetValueOrDefault((itemId, hq));
}
