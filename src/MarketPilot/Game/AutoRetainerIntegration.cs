using System;
using Dalamud.Plugin.Ipc;
using MarketPilot.Core.Tasks;

namespace MarketPilot.Game;

/// <summary>Public IPC contracts only. AutoRetainer remains optional; no API package required.</summary>
public sealed class AutoRetainerIntegration : IDisposable
{
    private const string Name = "MarketPilot";
    private readonly Plugin plugin;
    private readonly ICallGateSubscriber<object> requestEvent;
    private readonly ICallGateSubscriber<string, object> readyEvent;
    private readonly PostprocessGate gate = new();
    private readonly RetainerNavigation navigation;
    private readonly SellingGame game;
    private DateTimeOffset deadline;
    private DateTimeOffset probeAt;
    private bool available;
    private bool originallyOpen;
    private bool uiCaptured;
    private bool disposed;
    private string? callbackFailure;
    private string detail = "Waiting for AutoRetainer";
    public bool BlocksManualRuns => plugin.Settings.Selling.AfterAutoRetainer || gate.Pending ||
        plugin.Settings.Selling.DuringAutoRetainerRetainers || plugin.AutoRetainerRetainers.Pending;
    public bool Pending => gate.Pending;
    public bool CleanupPending => gate.State == PostprocessState.Failed;
    public string Status => gate.Pending ? detail : !plugin.Settings.Selling.AfterAutoRetainer ? "Off" :
        !available ? "AutoRetainer unavailable or unsupported" : !plugin.Settings.Selling.SellingEnabled ? "Enable Selling to arm" : detail;

    public AutoRetainerIntegration(Plugin plugin)
    {
        this.plugin = plugin; game = new(plugin); navigation = new(plugin);
        requestEvent = Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.OnCharacterAdditionalTask");
        readyEvent = Plugin.PluginInterface.GetIpcSubscriber<string, object>("AutoRetainer.OnCharacterReadyForPostprocess");
        requestEvent.Subscribe(Request);
        readyEvent.Subscribe(Granted);
    }

    private static void Call(string endpoint) => Plugin.PluginInterface.GetIpcSubscriber<object>(endpoint).InvokeAction();
    private static bool Busy() => Plugin.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.IsBusy").InvokeFunc();
    private static bool EndpointsAvailable() =>
        Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.Init").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<string, object>("AutoRetainer.RequestCharacterPostprocess").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.FinishCharacterPostprocessRequest").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.PluginState.DisableAllFunctions").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.PluginState.AbortAllTasks").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.IsBusy").HasFunction;
    private bool Enabled => plugin.Settings.Selling.AfterAutoRetainer && plugin.Settings.Selling.SellingEnabled && !plugin.Halt.IsHalted;
    private bool OtherRun => plugin.Selling.Running || plugin.RetainerRuns.Running || plugin.Buying.Running || plugin.CurrencyRuns.Running || plugin.Buying.CleanupPending ||
        plugin.AutoRetainerRetainers.Pending;

    private void SetStatus(string value)
    {
        detail = value;
        plugin.Decisions.Record("AutoRetainer", value, "Character postprocess handoff; one sales cycle.");
    }

    // Request must be synchronous inside the invitation; never manipulate native UI in IPC callbacks.
    private void Request()
    {
        if (disposed || !Enabled || OtherRun || gate.Pending || plugin.CurrentCharacter is not { } character) return;
        if (!EndpointsAvailable()) { available = false; SetStatus("Skipped: required AutoRetainer IPC unavailable"); return; }
        if (!Worlds.AtHome) { SetStatus("Skipped: selling needs your home world"); return; }
        if (plugin.Settings.Selling.Validate().Count != 0) { SetStatus("Skipped: invalid selling settings"); return; }
        if (!gate.Request(character.ContentId, plugin.Halt.Token)) return;
        deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        try
        {
            Call("AutoRetainer.Init");
            Plugin.PluginInterface.GetIpcSubscriber<string, object>("AutoRetainer.RequestCharacterPostprocess").InvokeAction(Name);
            SetStatus("Waiting for AutoRetainer handoff");
        }
        catch (Exception ex) { callbackFailure = "Request failed: " + ex.Message; }
    }

    private void Granted(string owner)
    {
        if (disposed || owner != Name || !gate.Grant()) return;
        deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        navigation.ResetHandoff();
        plugin.Pacing.Defer();
        SetStatus("Opening retainer list");
    }

    public void GuardSale()
    {
        if (!gate.Pending) return;
        CheckSession();
        if (gate.State != PostprocessState.Running) throw new InvalidOperationException("Sales outside AutoRetainer handoff.");
        if (!Busy()) throw new InvalidOperationException("AutoRetainer released its wait unexpectedly.");
    }

    public void Update()
    {
        if (disposed || CleanupPending) return;
        if (callbackFailure is { } error) { callbackFailure = null; Fail(error); return; }
        if (!gate.Pending)
        {
            if (DateTimeOffset.UtcNow < probeAt || !plugin.Settings.Selling.AfterAutoRetainer) return;
            probeAt = DateTimeOffset.UtcNow.AddSeconds(5);
            try { available = EndpointsAvailable(); if (available) { Call("AutoRetainer.Init"); _ = Busy(); } }
            catch { available = false; }
            return;
        }
        try
        {
            CheckSession();
            Call("AutoRetainer.Init");
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("AutoRetainer handoff timed out.");
            if (gate.State == PostprocessState.Requested) return;
            if (!Busy()) throw new InvalidOperationException("AutoRetainer stopped waiting; sales cancelled.");
            if (gate.State == PostprocessState.Granted)
            {
                if (OtherRun) throw new InvalidOperationException("Another AutoTataru run is active.");
                // Capture once, before the first possible bell interaction.
                if (!uiCaptured) { originallyOpen = navigation.ListReady; uiCaptured = true; }
                if (game.InventoryBusy() || !navigation.OpenNearbyBell()) return;
                gate.BeginRun();
                plugin.RetainerRuns.Start(fromAutoRetainer: true);
                if (!plugin.RetainerRuns.Running) throw new InvalidOperationException("Sales cycle did not start.");
                deadline = DateTimeOffset.UtcNow.AddHours(3);
                SetStatus("Selling after AutoRetainer");
            }
            else if (gate.State == PostprocessState.Running && !plugin.RetainerRuns.Running)
            {
                if (plugin.RetainerRuns.Status != "Complete" || plugin.Selling.Running)
                    throw new InvalidOperationException("Sales cycle did not complete normally.");
                gate.BeginRestore(); deadline = DateTimeOffset.UtcNow.AddSeconds(30);
                SetStatus("Returning control to AutoRetainer");
            }
            else if (gate.State == PostprocessState.Restoring && !game.InventoryBusy() && navigation.RestoreHandoff(originallyOpen))
            {
                if (!plugin.Pacing.TryAcquire("Return control to AutoRetainer")) return;
                Call("AutoRetainer.FinishCharacterPostprocessRequest");
                gate.Complete(); uiCaptured = false;
                SetStatus("Cycle complete; waiting for AutoRetainer");
            }
        }
        catch (Exception ex) { Fail(ex.Message); }
    }
    private void CheckSession()
    {
        gate.Check(plugin.CurrentCharacter?.ContentId, Enabled);
        if (!EndpointsAvailable()) throw new InvalidOperationException("AutoRetainer IPC disconnected.");
        if (!Worlds.AtHome) throw new InvalidOperationException("World changed during AutoRetainer handoff.");
    }

    private void Fail(string reason)
    {
        gate.Fail();
        plugin.Selling.Stop(); plugin.RetainerRuns.Stop();
        plugin.EmergencyStop("AutoRetainer integration: " + reason);
        SetStatus("Stopped: " + reason);
        AbortHandoff();
    }

    public void AbortHandoff()
    {
        if (!gate.Pending) return;
        gate.Fail();
        plugin.Selling.Stop(); plugin.RetainerRuns.Stop();
        // Never release the wait into another action after STOP or an uncertain transaction.
        var failure = Cleanup.Attempt(
            () => Call("AutoRetainer.PluginState.DisableAllFunctions"),
            () => Call("AutoRetainer.PluginState.AbortAllTasks"));
        if (failure == null)
        {
            try
            {
                if (gate.OwnsTurn) Call("AutoRetainer.FinishCharacterPostprocessRequest");
                gate.ClearAfterAbort(); uiCaptured = false;
                SetStatus("Stopped; inspect game, then restart AutoRetainer explicitly");
            }
            catch (Exception ex) { failure = ex; }
        }
        if (failure != null) SetStatus("Cleanup unresolved; stop AutoRetainer and retry cleanup: " + failure.Message);
    }

    public void Dispose()
    {
        disposed = true;
        var error = Cleanup.Attempt(() => requestEvent.Unsubscribe(Request),
            () => readyEvent.Unsubscribe(Granted), AbortHandoff);
        if (error != null) Plugin.Log.Warning("AutoRetainer disposal: " + error.Message);
    }
}
