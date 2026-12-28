namespace MarketPilot.Core.Config;

/// <summary>A key plus modifiers. <see cref="KeyCode"/> is a Windows virtual-key code (0 = unbound).</summary>
public sealed class Hotkey
{
    public int KeyCode { get; set; }
    public bool Ctrl { get; set; }
    public bool Shift { get; set; }
    public bool Alt { get; set; }

    public bool IsBound => KeyCode != 0;

    /// <summary>The same key with exactly the same modifiers.</summary>
    public bool Pressed(bool key, bool ctrl, bool shift, bool alt) =>
        IsBound && key && ctrl == Ctrl && shift == Shift && alt == Alt;

    /// <summary>
    /// For the emergency stop: the key and its modifiers are down, and any other modifier held as well does not matter
    /// (D-130). In a hurry a player may still be holding Shift, and the stop must work then too. The one exception is
    /// another binding on the same key that matches exactly, such as Ctrl+F12 beside a stop on F12: that press is its own.
    /// </summary>
    public bool PressedLoosely(bool key, bool ctrl, bool shift, bool alt, Hotkey? other = null)
    {
        if (!IsBound || !key || Ctrl && !ctrl || Shift && !shift || Alt && !alt) return false;
        return Pressed(key, ctrl, shift, alt) || other == null || other.KeyCode != KeyCode || !other.Pressed(key, ctrl, shift, alt);
    }

    public Hotkey Clone() => new() { KeyCode = KeyCode, Ctrl = Ctrl, Shift = Shift, Alt = Alt };
}

/// <summary>Global selling behavior. Defaults are conservative starting values; every one is a setting.</summary>
public sealed class SellingSettings
{
    public bool SellingEnabled { get; set; }

    /// <summary>Run one sales cycle during AutoRetainer's character postprocess handoff.</summary>
    public bool AfterAutoRetainer { get; set; }

    /// <summary>Sell on each retainer during AutoRetainer's per-retainer postprocess (works for single-character bell runs).</summary>
    public bool DuringAutoRetainerRetainers { get; set; }

    public bool LoopMode { get; set; }

    public int MinLoopIntervalMinutes { get; set; } = 30;

    /// <summary>
    /// Other retainers' session snapshots stay usable for this many minutes (minimum 30). When every
    /// available retainer's snapshot has at least 15 minutes left, sell-all skips its observation pass.
    /// 0 always observes first.
    /// </summary>
    public int SnapshotReuseMinutes { get; set; } = 60;

    /// <summary>Age limit for other retainers' snapshots used by listing caps and ownership checks.</summary>
    public TimeSpan SnapshotMaxAge => TimeSpan.FromMinutes(Math.Max(30, SnapshotReuseMinutes));

    /// <summary>Only reprice when the new price differs by more than this percentage.</summary>
    public decimal RepriceThresholdPercent { get; set; } = 1;

    /// <summary>Don't reprice listings changed less than this many minutes ago.</summary>
    public int MinMinutesBetweenReprices { get; set; } = 30;

    public bool DontUndercutOwnListings { get; set; } = true;

    /// <summary>
    /// Live selling never prices above the history reference plus this percentage, even to undercut a higher ask
    /// (19:23: a lone 499,999 ask produced 499,998 against a 98,687 reference). 100 = at most 2× reference.
    /// </summary>
    public int MaxAboveReferencePercent { get; set; } = 100;

    /// <summary>
    /// On (default): an entry with no typed minimum price sells on a floor worked out in each run from recent sales and
    /// the NPC sell price (M18c, D-122). Off: such an entry is skipped and logged, as it was before. A typed minimum
    /// is always a fixed floor, whatever this says.
    /// </summary>
    public bool AutomaticMinPrice { get; set; } = true;

    /// <summary>Skip a retainer unless it has at least this many free market slots.</summary>
    public int MinFreeSlots { get; set; }

    public PricingStrategy DefaultStrategy { get; set; } = PricingStrategy.HistoryBand;

    public UndercutSetting DefaultUndercut { get; set; } = UndercutSetting.OneGil();

    /// <summary>Recent sales considered by history-based strategies.</summary>
    public int HistorySampleSize { get; set; } = 20;

    public Hotkey AddHoveredItemHotkey { get; set; } = new();

    public Hotkey EmergencyStopHotkey { get; set; } = new();

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (MinLoopIntervalMinutes < 1) errors.Add("Loop interval must be at least 1 minute.");
        if (SnapshotReuseMinutes is < 0 or > 120) errors.Add("Snapshot reuse must be 0–120 minutes.");
        if (AfterAutoRetainer && DuringAutoRetainerRetainers)
            errors.Add("Choose one AutoRetainer mode: after character processing or during retainer processing.");
        if (DuringAutoRetainerRetainers && SnapshotReuseMinutes == 0)
            errors.Add("Selling during AutoRetainer retainer processing needs snapshot reuse above 0 minutes.");
        if (MaxAboveReferencePercent is < 20 or > 1000) errors.Add("Max above history reference must be 20–1000%.");
        if (RepriceThresholdPercent < 0) errors.Add("Reprice threshold cannot be negative.");
        if (MinMinutesBetweenReprices < 0) errors.Add("Minutes between reprices cannot be negative.");
        if (MinFreeSlots is < 0 or > 20) errors.Add("Min free slots must be 0–20.");
        if (HistorySampleSize is < 3 or > 200) errors.Add("History sample size must be 3–200.");
        if (DefaultStrategy == PricingStrategy.GlobalDefault) errors.Add("Default strategy must be a concrete strategy.");
        errors.AddRange(DefaultUndercut.Validate());
        return errors;
    }
}
