using MarketPilot.Core.Config;

namespace MarketPilot.Core.Onboarding;

/// <summary>
/// Where the player is with the welcome guide, the getting-started checklist and the tab tips (M14, D-102). Kept in the
/// plugin configuration outside Settings, so progress never trips a run's settings guard.
/// </summary>
public sealed class OnboardingState
{
    /// <summary>Set on a fresh install: the welcome opens by itself once, when a character is logged in.</summary>
    public bool AutoOpenPending { get; set; }

    /// <summary>
    /// This install began with the guide, rather than getting it in an update. Existing users see the checklist and
    /// tips only once they open the guide from About.
    /// </summary>
    public bool FreshInstall { get; set; }

    public DateTimeOffset? GuideOpenedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>The page the guide was left on, so it resumes there.</summary>
    public string Page { get; set; } = "";

    /// <summary>Checklist items done, by <see cref="ChecklistItem"/> name.</summary>
    public HashSet<string> Done { get; set; } = [];

    public bool ChecklistHidden { get; set; }

    /// <summary>Main-window tabs whose one-time tip has been dismissed.</summary>
    public HashSet<string> TipsSeen { get; set; } = [];

    /// <summary>The checklist and tab tips appear for a fresh install, or once an existing user has opened the guide.</summary>
    public bool Guiding => FreshInstall || GuideOpenedAt != null;

    public bool IsDone(ChecklistItem item) => Done.Contains(item.ToString());

    /// <summary>True when the item was newly ticked.</summary>
    public bool Tick(ChecklistItem item) => Done.Add(item.ToString());
}

/// <summary>The getting-started checklist, in the order a new player meets them.</summary>
public enum ChecklistItem { SellListItem, RetainerVisited, SellAll, BuyListItem, PriceScan, BuyRun, DecisionLog }

public static class Checklist
{
    public static readonly ChecklistItem[] All = Enum.GetValues<ChecklistItem>();

    /// <summary>
    /// The checklist item a decision-log entry completes, if any. Only events that already exist are used, so the
    /// checklist needs no hooks of its own: a completed Sell All, a completed price scan, a completed buy run.
    /// </summary>
    public static ChecklistItem? FromDecision(string action, string decision) => (action, decision) switch
    {
        ("Retainers", "Complete") => ChecklistItem.SellAll,
        ("Buy", "Scan complete") => ChecklistItem.PriceScan,
        ("Buy run", "Complete") => ChecklistItem.BuyRun,
        _ => null,
    };
}

public enum PricingPreset { Gentle, Standard, Competitive, Custom }

/// <summary>
/// Pricing styles for newcomers (M14, user-approved values). Each sets only the flat undercut, the reprice threshold
/// and the minutes between reprices; everything else stays as it is and every value remains editable in Settings.
/// </summary>
public static class PricingPresets
{
    public static (decimal Threshold, int Minutes)? Values(PricingPreset preset) => preset switch
    {
        PricingPreset.Gentle => (3, 60),
        PricingPreset.Standard => (1, 30),
        PricingPreset.Competitive => (0, 10),
        _ => null,
    };

    public static void Apply(PricingPreset preset, SellingSettings settings)
    {
        if (Values(preset) is not { } values) return;
        settings.DefaultUndercut = UndercutSetting.OneGil();
        settings.RepriceThresholdPercent = values.Threshold;
        settings.MinMinutesBetweenReprices = values.Minutes;
    }

    /// <summary>The preset the current settings match exactly, or Custom.</summary>
    public static PricingPreset Detect(SellingSettings settings)
    {
        if (settings.DefaultUndercut is not { Mode: UndercutMode.Flat, Amount: 1 }) return PricingPreset.Custom;
        foreach (var preset in new[] { PricingPreset.Gentle, PricingPreset.Standard, PricingPreset.Competitive })
            if (Values(preset) is { } v && v.Threshold == settings.RepriceThresholdPercent &&
                v.Minutes == settings.MinMinutesBetweenReprices)
                return preset;
        return PricingPreset.Custom;
    }
}
