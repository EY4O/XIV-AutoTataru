using System;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MarketPilot.Game;

/// <summary>
/// Per-retainer AutoRetainer postprocess (D-040). Public IPC contracts only (AutoRetainerAPI ApiConsts/AutoRetainerApi,
/// MIT; provider Modules/IPC.cs and Scheduler/Tasks/TaskPostprocessRetainerIPC.cs, BSD-3-Clause; contracts read, no
/// code copied). AutoRetainer invites plugins after its own retainer tasks, with that retainer's menu open, and
/// selects Quit itself once the turn is finished. Works for single-character bell runs.
/// </summary>
public sealed unsafe class AutoRetainerRetainerHandoff : IDisposable
{
    private const string Name = "MarketPilot";
    private enum Stage { Idle, Requested, Granted, Running, Failed }
    private readonly Plugin plugin;
    private readonly ICallGateSubscriber<string, object> invite;
    private readonly ICallGateSubscriber<string, string, object> ready;
    private readonly RetainerNavigation navigation;
    private Stage stage;
    private string? retainer;
    private DateTimeOffset deadline;
    private string? callbackFailure;
    private bool releaseUnexpected;
    private bool disposed;
    private string detail = "Waiting for AutoRetainer";

    public bool Pending => stage is Stage.Requested or Stage.Granted or Stage.Running;
    public bool CleanupPending => stage == Stage.Failed;
    public string Status => Pending || CleanupPending ? detail : !plugin.Settings.Selling.DuringAutoRetainerRetainers ? "Off" :
        !plugin.Settings.Selling.SellingEnabled ? "Enable Selling to arm" : detail;

    public AutoRetainerRetainerHandoff(Plugin plugin)
    {
        this.plugin = plugin; navigation = new(plugin);
        invite = Plugin.PluginInterface.GetIpcSubscriber<string, object>("AutoRetainer.OnRetainerAdditionalTask");
        ready = Plugin.PluginInterface.GetIpcSubscriber<string, string, object>("AutoRetainer.OnRetainerReadyForPostprocess");
        invite.Subscribe(Invite);
        ready.Subscribe(Ready);
    }

    private static void Call(string endpoint) => Plugin.PluginInterface.GetIpcSubscriber<object>(endpoint).InvokeAction();
    private static bool EndpointsAvailable() =>
        Plugin.PluginInterface.GetIpcSubscriber<string, object>("AutoRetainer.RequestPostprocess").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.FinishPostprocessRequest").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.PluginState.DisableAllFunctions").HasAction &&
        Plugin.PluginInterface.GetIpcSubscriber<object>("AutoRetainer.PluginState.AbortAllTasks").HasAction;
    private bool Enabled => plugin.Settings.Selling.DuringAutoRetainerRetainers && plugin.Settings.Selling.SellingEnabled && !plugin.Halt.IsHalted;
    private bool OtherRun => plugin.Selling.Running || plugin.RetainerRuns.Running || plugin.Buying.Running || plugin.CurrencyRuns.Running || plugin.Buying.CleanupPending ||
        plugin.AutoRetainer.Pending;

    private void SetStatus(string value, string? name = null)
    {
        detail = value;
        plugin.Decisions.Record("AutoRetainer", value, "Retainer postprocess turn; one retainer.", retainer: name);
    }

    // Invitation: the request must be synchronous inside it. Never touch native UI in IPC callbacks.
    private void Invite(string name)
    {
        if (disposed || !plugin.Settings.Selling.DuringAutoRetainerRetainers) return;
        // The mode is on: say why a retainer is skipped instead of ignoring AutoRetainer silently.
        if (plugin.Halt.IsHalted) { SetStatus("Skipped: halted — press Resume to allow turns", name); return; }
        if (!plugin.Settings.Selling.SellingEnabled) { SetStatus("Skipped: Selling is off", name); return; }
        if (CleanupPending) { SetStatus("Skipped: previous AutoRetainer cleanup unresolved", name); return; }
        if (Pending || OtherRun || plugin.CurrentCharacter == null) { SetStatus("Skipped: another run or turn is active", name); return; }
        if (!EndpointsAvailable()) { SetStatus("Skipped: required AutoRetainer IPC unavailable", name); return; }
        if (!Worlds.AtHome) { SetStatus("Skipped: selling needs your home world", name); return; }
        if (plugin.Settings.Selling.Validate().Count != 0) { SetStatus("Skipped: invalid selling settings", name); return; }
        try
        {
            Plugin.PluginInterface.GetIpcSubscriber<string, object>("AutoRetainer.RequestPostprocess").InvokeAction(Name);
            stage = Stage.Requested; retainer = name;
            // AutoRetainer runs other plugins' turns first; its own lock has no time limit.
            deadline = DateTimeOffset.UtcNow.AddMinutes(10);
            SetStatus("Requested retainer turn", name);
        }
        catch (Exception ex) { callbackFailure = "Request failed: " + ex.Message; }
    }

    private void Ready(string owner, string name)
    {
        if (disposed || owner != Name) return;
        if (stage != Stage.Requested || name != retainer) { releaseUnexpected = true; return; }
        stage = Stage.Granted;
        deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        plugin.Pacing.Defer();
        SetStatus("Retainer turn granted", name);
    }

    public void Update()
    {
        if (disposed) return;
        if (releaseUnexpected)
        {
            // AutoRetainer waits without limit for our Finish; never leave an unexpected turn unreleased.
            releaseUnexpected = false;
            try { Call("AutoRetainer.FinishPostprocessRequest"); SetStatus("Released an unexpected retainer turn"); }
            catch (Exception ex) { Fail("Could not release an unexpected turn: " + ex.Message); }
            return;
        }
        if (callbackFailure is { } error) { callbackFailure = null; Fail(error); return; }
        if (!Pending) return;
        try
        {
            if (plugin.Halt.IsHalted) throw new InvalidOperationException("Halted during AutoRetainer retainer turn.");
            if (!plugin.Settings.Selling.DuringAutoRetainerRetainers || !plugin.Settings.Selling.SellingEnabled)
                throw new InvalidOperationException("Setting changed during AutoRetainer retainer turn.");
            if (!EndpointsAvailable()) throw new InvalidOperationException("AutoRetainer IPC disconnected.");
            if (stage == Stage.Requested)
            {
                // No turn was granted, so no UI was touched: let the request expire without stopping AutoRetainer.
                if (DateTimeOffset.UtcNow >= deadline) { stage = Stage.Idle; SetStatus("Request expired without a turn", retainer); }
                return;
            }
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException($"AutoRetainer retainer turn timed out ({stage}).");
            if (stage == Stage.Granted)
            {
                if (OtherRun) throw new InvalidOperationException("Another AutoTataru run is active.");
                // AutoRetainer hands over with this retainer's menu open (TaskPostprocessRetainerIPC before SelectQuit).
                var manager = RetainerManager.Instance();
                var active = manager == null ? null : manager->GetActiveRetainer();
                if (active == null || active->NameString != retainer || !navigation.MenuReady(active->RetainerId)) return;
                plugin.RetainerRuns.StartAutoRetainerVisit(retainer!);
                if (!plugin.RetainerRuns.Running) throw new InvalidOperationException("Retainer turn did not start; inspect its log.");
                stage = Stage.Running; deadline = DateTimeOffset.UtcNow.AddMinutes(30);
                SetStatus("Selling during AutoRetainer", retainer);
                return;
            }
            if (plugin.RetainerRuns.Running) return;
            if (plugin.RetainerRuns.Status != "Complete" || plugin.Selling.Running)
                throw new InvalidOperationException("Retainer turn did not complete normally: " + plugin.RetainerRuns.Status);
            if (!plugin.Pacing.TryAcquire("Return retainer to AutoRetainer")) return;
            Call("AutoRetainer.FinishPostprocessRequest");
            stage = Stage.Idle;
            SetStatus("Turn complete; returned to AutoRetainer", retainer);
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    private void Fail(string reason)
    {
        var hadTurn = stage is Stage.Granted or Stage.Running;
        var hadRequest = Pending;
        stage = Stage.Failed;
        plugin.Selling.Stop(); plugin.RetainerRuns.Stop();
        plugin.EmergencyStop("AutoRetainer retainer turn: " + reason);
        SetStatus("Stopped: " + reason, retainer);
        if (hadRequest) Cleanup(hadTurn); else stage = Stage.Idle;
    }

    /// <summary>Same policy as D-021: stop AutoRetainer before releasing its wait after STOP or failure.</summary>
    public void Cleanup(bool ownsTurn = true)
    {
        var failure = Core.Tasks.Cleanup.Attempt(
            () => Call("AutoRetainer.PluginState.DisableAllFunctions"),
            () => Call("AutoRetainer.PluginState.AbortAllTasks"));
        if (failure == null)
        {
            try
            {
                if (ownsTurn) Call("AutoRetainer.FinishPostprocessRequest");
                stage = Stage.Idle;
                SetStatus("Stopped; inspect game, then restart AutoRetainer explicitly", retainer);
            }
            catch (Exception ex) { failure = ex; }
        }
        if (failure != null) SetStatus("Cleanup unresolved; stop AutoRetainer and retry cleanup: " + failure.Message, retainer);
    }

    public void Dispose()
    {
        disposed = true;
        var error = Core.Tasks.Cleanup.Attempt(() => invite.Unsubscribe(Invite), () => ready.Unsubscribe(Ready),
            () => { if (Pending) { var owns = stage is Stage.Granted or Stage.Running; plugin.Selling.Stop(); plugin.RetainerRuns.Stop(); Cleanup(owns); } });
        if (error != null) Plugin.Log.Warning("AutoRetainer retainer handoff disposal: " + error.Message);
    }
}
