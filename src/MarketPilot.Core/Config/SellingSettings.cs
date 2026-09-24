namespace MarketPilot.Core.Config;

/// <summary>A key plus modifiers. <see cref="KeyCode"/> is a Windows virtual-key code (0 = unbound).</summary>
public sealed class Hotkey
{
    public int KeyCode { get; set; }
    public bool Ctrl { get; set; }
    public bool Shift { get; set; }
    public bool Alt { get; set; }

    public bool IsBound => KeyCode != 0;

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
