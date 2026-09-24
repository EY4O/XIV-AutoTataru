using System.Text.Json;
using MarketPilot.Core.Config;
using MarketPilot.Core.Onboarding;
using Xunit;

namespace MarketPilot.Core.Tests;

public class OnboardingTests
{
    [Fact] public void Presets_ApplyTheApprovedValues_AndAreRecognised()
    {
        var s = new SellingSettings();
        Assert.Equal(PricingPreset.Standard, PricingPresets.Detect(s)); // today's defaults are Standard

        PricingPresets.Apply(PricingPreset.Gentle, s);
        Assert.Equal((3m, 60), (s.RepriceThresholdPercent, s.MinMinutesBetweenReprices));
        Assert.Equal(PricingPreset.Gentle, PricingPresets.Detect(s));

        PricingPresets.Apply(PricingPreset.Competitive, s);
        Assert.Equal((0m, 10), (s.RepriceThresholdPercent, s.MinMinutesBetweenReprices));
        Assert.Equal(PricingPreset.Competitive, PricingPresets.Detect(s));
    }

    [Fact] public void Presets_CustomLeavesSettingsAlone_AndAnythingElseIsCustom()
    {
        var s = new SellingSettings { RepriceThresholdPercent = 2, MinMinutesBetweenReprices = 45 };
        PricingPresets.Apply(PricingPreset.Custom, s);
        Assert.Equal((2m, 45), (s.RepriceThresholdPercent, s.MinMinutesBetweenReprices));
        Assert.Equal(PricingPreset.Custom, PricingPresets.Detect(s));

        var percent = new SellingSettings { DefaultUndercut = new() { Mode = UndercutMode.Percent, Amount = 1 } };
        Assert.Equal(PricingPreset.Custom, PricingPresets.Detect(percent)); // a percent undercut is not a preset
    }

    [Fact] public void Checklist_TicksFromExistingDecisionEvents()
    {
        Assert.Equal(ChecklistItem.SellAll, Checklist.FromDecision("Retainers", "Complete"));
        Assert.Equal(ChecklistItem.PriceScan, Checklist.FromDecision("Buy", "Scan complete"));
        Assert.Equal(ChecklistItem.BuyRun, Checklist.FromDecision("Buy run", "Complete"));
        Assert.Null(Checklist.FromDecision("Buy run", "Stopped"));
        Assert.Null(Checklist.FromDecision("Sell run", "Complete")); // one retainer is not a Sell All
    }

    [Fact] public void State_GuidesFreshInstallsAndExistingUsersWhoOpenedIt_AndRoundTrips()
    {
        var existing = new OnboardingState();
        Assert.False(existing.Guiding);
        existing.GuideOpenedAt = DateTimeOffset.UnixEpoch;
        Assert.True(existing.Guiding);

        var fresh = new OnboardingState { FreshInstall = true, AutoOpenPending = true };
        Assert.True(fresh.Guiding);
        Assert.True(fresh.Tick(ChecklistItem.SellAll));
        Assert.False(fresh.Tick(ChecklistItem.SellAll));
        fresh.TipsSeen.Add("Sell List");

        var again = JsonSerializer.Deserialize<OnboardingState>(JsonSerializer.Serialize(fresh))!;
        Assert.True(again.IsDone(ChecklistItem.SellAll));
        Assert.Contains("Sell List", again.TipsSeen);
        Assert.True(again.AutoOpenPending);
    }
}
