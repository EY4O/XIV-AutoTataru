using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using MarketPilot.Core.Tasks;
using MarketPilot.Game;

namespace MarketPilot.Tasks;

public sealed class MultiRetainerRun
{
    private readonly Plugin plugin;
    private readonly RetainerNavigation navigation;
    private readonly TaskRunner runner;
    private ulong character;
    private readonly SettingsGuard settingsGuard;
    private DateTimeOffset? nextRun;
    private bool wasRunning;
    private bool externalHandoff;
    private System.Threading.CancellationToken sessionToken;
    public bool Running => runner.Running || nextRun != null;
    /// <summary>Loop mode is waiting for its next run; nothing is in progress.</summary>
    public bool LoopWaiting => nextRun != null && !runner.Running;
    public string Status => nextRun is { } next ? $"Next run at {next.ToLocalTime():HH:mm:ss}" : runner.Status;

    public MultiRetainerRun(Plugin plugin)
    {
        this.plugin = plugin; runner = new(plugin.Halt); navigation = new(plugin);
        settingsGuard = new(Config, () => plugin.SettingsRevision);
        runner.Changed += status => plugin.Decisions.Record("Retainers", status, "Sequential run; stop/restart on uncertain state.");
    }
    private string Config() => JsonSerializer.Serialize(plugin.Settings);

    public void Start(bool fromAutoRetainer = false)
    {
        if (Running || plugin.Selling.Running || plugin.Buying.Running || plugin.CurrencyRuns.Running || plugin.Halt.IsHalted) return;
        try
        {
            if (plugin.Buying.CleanupPending) throw new InvalidOperationException("Resolve travel cleanup before selling.");
            if (!fromAutoRetainer && plugin.AutoRetainer.BlocksManualRuns)
                throw new InvalidOperationException("AutoRetainer integration owns scheduling. Disable it for manual runs.");
            if (!plugin.Settings.Selling.SellingEnabled || plugin.CurrentCharacter == null)
                throw new InvalidOperationException("Log in and enable Selling first.");
            var roster = navigation.Roster();
            character = plugin.CurrentCharacter.Value.ContentId; settingsGuard.Begin(); sessionToken = plugin.Halt.Token;
            externalHandoff = fromAutoRetainer;
            var steps = new List<RunStep>();
            // Listing caps/own-price protection need every retainer's listings. Reuse recent matching session
            // snapshots when all qualify; otherwise refresh every retainer first.
            var stale = navigation.StaleSnapshot(roster);
            plugin.Decisions.Record("Retainers", stale == null ? "Single pass" : "Observe first",
                stale == null ? "All retainer snapshots are recent and match live listing counts." : $"Full observation: {stale}.");
            if (stale != null) foreach (var retainer in roster) Visit(steps, retainer, false, history: false);
            foreach (var retainer in roster) Visit(steps, retainer, true);
            runner.Start(steps); wasRunning = true;
        }
        catch (Exception ex) { plugin.Decisions.Record("Retainers", "Not started", ex.Message); Plugin.ChatGui.PrintError(ex.Message, "AutoTataru", null); }
    }

    /// <summary>
    /// One retainer during AutoRetainer's per-retainer postprocess (D-040): starts and ends at that retainer's menu.
    /// Sells only when every other available retainer has a recent matching snapshot; otherwise observes only.
    /// </summary>
    public void StartAutoRetainerVisit(string name)
    {
        if (Running || plugin.Selling.Running || plugin.Buying.Running || plugin.CurrencyRuns.Running || plugin.Halt.IsHalted)
            throw new InvalidOperationException("AutoTataru is busy or halted.");
        if (!plugin.Settings.Selling.SellingEnabled || plugin.CurrentCharacter == null)
            throw new InvalidOperationException("Log in and enable Selling first.");
        var roster = navigation.Roster(requireList: false);
        var match = roster.Where(r => r.Name == name).ToArray();
        if (match.Length != 1) throw new InvalidOperationException($"{name} is not exactly one available retainer.");
        var retainer = match[0];
        character = plugin.CurrentCharacter.Value.ContentId; settingsGuard.Begin(); sessionToken = plugin.Halt.Token;
        externalHandoff = true;
        // A single-retainer turn lasts minutes, so a 5-minute validity margin suffices (full passes keep 15).
        var stale = navigation.StaleSnapshot(roster.Where(r => r.Id != retainer.Id).ToArray(), marginMinutes: 5);
        plugin.Decisions.Record("Retainers", stale == null ? "AutoRetainer turn: sell" : "AutoRetainer turn: observe only",
            stale == null ? "Other retainers' snapshots are recent and match live counts." :
                $"Listing caps need every retainer: {stale}. Selling resumes on a later AutoRetainer pass.", retainer: name);
        var steps = new List<RunStep>();
        Visit(steps, retainer, stale == null, fromMenu: true);
        runner.Start(steps); wasRunning = true;
    }

    private void Visit(List<RunStep> steps, (ulong Id, string Name) retainer, bool sell, bool fromMenu = false, bool history = true)
    {
        var selected = false;
        if (!fromMenu) steps.Add(new($"Open {retainer.Name}", () =>
        {
            Guard(); if (!navigation.ListReady) return StepResult.Wait;
            if (!selected) { if (!navigation.Select(retainer.Name)) return StepResult.Wait; selected = true; }
            return StepResult.Done;
        }, TimeSpan.FromSeconds(20)));
        steps.Add(new($"Open market: {retainer.Name}", () =>
        { Guard(); if (navigation.AdvanceTalk(retainer.Name)) return StepResult.Wait; return navigation.SelectMenu(2380, retainer.Id) ? StepResult.Done : StepResult.Wait; }, TimeSpan.FromSeconds(20)));
        var openedAt = DateTimeOffset.MinValue;
        steps.Add(new($"Observe {retainer.Name}", () =>
        {
            Guard(); if (openedAt == DateTimeOffset.MinValue) openedAt = DateTimeOffset.UtcNow;
            return plugin.Observations.Retainers.Any(r => r.RetainerId == retainer.Id && r.CapturedAt > openedAt.AddSeconds(2))
                ? StepResult.Done : StepResult.Wait;
        }, TimeSpan.FromSeconds(20)));
        if (sell)
        {
            var started = false;
            steps.Add(new($"Sell: {retainer.Name}", () =>
            {
                Guard();
                if (!started)
                {
                    var snapshot = plugin.Observations.Retainers.FirstOrDefault(r => r.RetainerId == retainer.Id);
                    if (snapshot != null && 20 - snapshot.Listings.Length < plugin.Settings.Selling.MinFreeSlots)
                    {
                        plugin.Decisions.Record("Retainers", "Skipped", "Minimum free slots not met.", retainer: retainer.Name);
                        return StepResult.Done;
                    }
                    plugin.Selling.Start(externalHandoff); started = true;
                    if (!plugin.Selling.Running) throw new InvalidOperationException("Retainer run could not start; inspect its log.");
                }
                if (plugin.Selling.Running) return StepResult.Wait;
                if (plugin.Selling.Status != "Complete") throw new InvalidOperationException("Retainer run stopped: " + plugin.Selling.Status);
                return StepResult.Done;
                // A backstop only (D-121): every step of the retainer's own run has its limit, and a long Sell List took
                // more than the 15 minutes this step once allowed. A stopped or failed run still fails here at once.
            }, TimeSpan.FromHours(2)));
        }
        var closeSent = false;
        steps.Add(new($"Close market: {retainer.Name}", () =>
        { Guard(); return navigation.CloseMarket(retainer.Id, ref closeSent) ? StepResult.Done : StepResult.Wait; }, TimeSpan.FromSeconds(10)));
        // One history read per processed retainer, including observe-only AutoRetainer turns.
        // The preliminary all-retainer observation pass skips it to avoid a duplicate visit.
        if (history) steps.AddRange(new RetainerSaleHistory(plugin, retainer.Id, retainer.Name, Guard).Steps());
        if (fromMenu)
        {
            // Hand back exactly where AutoRetainer left it: this retainer's menu. AutoRetainer selects Quit itself.
            steps.Add(new($"Return to menu: {retainer.Name}", () =>
            { Guard(); if (navigation.AdvanceTalk(retainer.Name)) return StepResult.Wait; return navigation.MenuReady(retainer.Id) ? StepResult.Done : StepResult.Wait; },
                TimeSpan.FromSeconds(20)));
            return;
        }
        steps.Add(new($"Dismiss {retainer.Name}", () =>
        { Guard(); if (navigation.AdvanceTalk(retainer.Name)) return StepResult.Wait; return navigation.SelectMenu(2383, retainer.Id) ? StepResult.Done : StepResult.Wait; }, TimeSpan.FromSeconds(20)));
        steps.Add(new("Wait for retainer list", () =>
        { Guard(); if (navigation.AdvanceTalk(retainer.Name)) return StepResult.Wait; return navigation.ListReady ? StepResult.Done : StepResult.Wait; }, TimeSpan.FromSeconds(20)));
    }

    private void Guard()
    {
        if (plugin.CurrentCharacter?.ContentId != character || settingsGuard.Changed() || !plugin.Settings.Selling.SellingEnabled)
            throw new InvalidOperationException("Character or settings changed; restart explicitly.");
    }

    public void Update()
    {
        if (Running && (plugin.Halt.IsHalted || sessionToken.IsCancellationRequested)) { Stop(); return; }
        if (nextRun != null)
        {
            try { Guard(); }
            catch (Exception ex) { Stop(); plugin.EmergencyStop(ex.Message); return; }
            if (DateTimeOffset.UtcNow < nextRun) return;
            nextRun = null; Start(); return;
        }
        runner.Tick();
        if (wasRunning && !runner.Running)
        {
            wasRunning = false;
            if (runner.Status == "Complete" && !externalHandoff && plugin.Settings.Selling.LoopMode && !plugin.Halt.IsHalted)
            {
                nextRun = DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, plugin.Settings.Selling.MinLoopIntervalMinutes));
                plugin.Decisions.Record("Loop", "Scheduled", $"Next sell-all at {nextRun.Value.ToLocalTime():HH:mm:ss}.");
            }
        }
    }
    public void Stop() { nextRun = null; wasRunning = false; runner.Stop("Stopped; restart explicitly"); }

    /// <summary>Cancels a scheduled loop run that has not started; nothing else is touched.</summary>
    public void CancelLoop()
    {
        if (!LoopWaiting) return;
        nextRun = null;
        plugin.Decisions.Record("Loop", "Cancelled", "Scheduled sell-all cancelled from the quick bar.");
    }
}
