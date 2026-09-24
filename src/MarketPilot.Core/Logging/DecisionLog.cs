namespace MarketPilot.Core.Logging;

/// <summary>One structured record of something the plugin decided and why.</summary>
public sealed record DecisionEntry(
    DateTimeOffset Time,
    string Action,
    string Decision,
    string Reason,
    string? Item = null,
    string? Retainer = null,
    Pricing.PricingResult? Pricing = null);

/// <summary>Thread-safe, bounded, in-memory decision log. Oldest entries are dropped first.</summary>
public sealed class DecisionLog
{
    private readonly object gate = new();
    private readonly LinkedList<DecisionEntry> entries = new();
    private readonly Func<DateTimeOffset> clock;

    public DecisionLog(int capacity = 2000, Func<DateTimeOffset>? clock = null)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        this.clock = clock ?? (() => DateTimeOffset.Now);
    }

    public int Capacity { get; }

    /// <summary>Raised after an entry is recorded (on the caller's thread).</summary>
    public event Action<DecisionEntry>? Added;

    public DecisionEntry Record(string action, string decision, string reason, string? item = null, string? retainer = null,
        Pricing.PricingResult? pricing = null)
    {
        var entry = new DecisionEntry(clock(), action, decision, reason, item, retainer, pricing);
        lock (gate)
        {
            entries.AddLast(entry);
            while (entries.Count > Capacity) entries.RemoveFirst();
        }
        Added?.Invoke(entry);
        return entry;
    }

    /// <summary>Snapshot, oldest first.</summary>
    public IReadOnlyList<DecisionEntry> Snapshot()
    {
        lock (gate) return entries.ToList();
    }

    public int Count
    {
        get { lock (gate) return entries.Count; }
    }

    public void Clear()
    {
        lock (gate) entries.Clear();
    }
}
