using System.Diagnostics;

namespace MarketPilot.Core.Tasks;

/// <summary>One shared, monotonic submission interval. Does not replace readiness or confirmation.</summary>
public sealed class ActionPacer(HaltSwitch halt, Func<int> intervalMilliseconds, Func<TimeSpan>? clock = null)
{
    private readonly Func<TimeSpan> now = clock ?? (() => Stopwatch.GetElapsedTime(0));
    private TimeSpan? last;
    private TimeSpan previousInterval;
    private TimeSpan Interval => TimeSpan.FromMilliseconds(Math.Clamp(intervalMilliseconds(), 1000, 5000));
    public event Action<string>? Allowed;

    public bool TryAcquire(string action)
    {
        if (halt.IsHalted) return false;
        var time = now();
        var interval = Interval;
        var gap = interval > previousInterval ? interval : previousInterval;
        if (last is { } submitted && time - submitted < gap) return false;
        last = time; previousInterval = interval;
        Allowed?.Invoke(action);
        return true;
    }

    /// <summary>Wait a full interval after another plugin hands over the UI.</summary>
    public void Defer() { last = now(); previousInterval = Interval; }
}
