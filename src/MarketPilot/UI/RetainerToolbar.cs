using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace MarketPilot.UI;

/// <summary>Quick actions above the right edge of the native retainer list: Sales Loop, Sell All, window, settings.</summary>
public sealed unsafe class RetainerToolbar(Plugin plugin)
{
    private const ImGuiWindowFlags Flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
        ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
        ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse;

    public void Draw()
    {
        if (!plugin.Configuration.ShowRetainerToolbar) return;
        var list = Plugin.GameGui.GetAddonByName<AtkUnitBase>("RetainerList");
        if (list == null || !list->IsVisible) return;
        // Bottom-right of the toolbar touches the list's top-right; AutoRetainer's bar sits on the left.
        var anchor = ImGuiHelpers.MainViewport.Pos + new Vector2(list->X + list->GetScaledWidth(true), list->Y);
        ImGui.SetNextWindowPos(anchor, ImGuiCond.Always, new Vector2(1, 1));
        var theme = Theme.Push(); // the bar wears the theme too (D-111)
        try { DrawBar(); }
        finally { Theme.Pop(theme); }
    }

    private void DrawBar()
    {
        if (!ImGui.Begin("###MarketPilotRetainerToolbar", Flags)) { ImGui.End(); return; }

        var runs = plugin.RetainerRuns;
        var busy = runs.Running || plugin.Selling.Running || plugin.Buying.Running || plugin.CurrencyRuns.Running;
        var halted = plugin.Halt.IsHalted;
        var s = plugin.Settings.Selling;

        // Same setting as the header's AutoRetainer checkbox (D-046); locked while a run or turn is active.
        ImGui.BeginDisabled(plugin.RunActive);
        var autoRetainer = s.DuringAutoRetainerRetainers;
        if (ImGui.Checkbox("AutoRetainer##mpAutoRetainer", ref autoRetainer)) { s.DuringAutoRetainerRetainers = autoRetainer; plugin.MarkDirty(); }
        ImGui.EndDisabled();
        Tip(plugin.RunActive ? "Locked while a run or AutoRetainer turn is active." : autoRetainer
            ? "On: AutoTataru sells on each retainer after AutoRetainer finishes it. Sell All and Sales Loop are blocked."
            : "Off: AutoRetainer runs without AutoTataru.");
        ImGui.SameLine();

        // Sales Loop turns on Selling and Loop together; unticking only turns Loop off (Selling stays for AutoRetainer mode
        // and is controlled in the main window header). Locked while busy: any settings change stops an active run.
        // While the loop only waits for its next run, unticking cancels that scheduled run cleanly first.
        var locked = busy && !runs.LoopWaiting;
        ImGui.BeginDisabled(locked);
        var salesLoop = s.SellingEnabled && s.LoopMode;
        if (ImGui.Checkbox("Sales Loop##mpSalesLoop", ref salesLoop))
        {
            if (!salesLoop) runs.CancelLoop();
            if (salesLoop) s.SellingEnabled = true;
            s.LoopMode = salesLoop;
            plugin.MarkDirty();
        }
        ImGui.EndDisabled();
        Tip(locked ? "Locked while a run is active." : runs.LoopWaiting ? $"{runs.Status}. Untick to cancel the loop." :
            $"Turns on Selling and repeats Sell All every {s.MinLoopIntervalMinutes} min. Unticking turns only the loop off.");

        ImGui.SameLine();
        ImGui.BeginDisabled(busy || halted || plugin.AutoRetainer.BlocksManualRuns);
        if (Theme.PrimaryIconButtonWithText(FontAwesomeIcon.Play, "Sell All")) runs.Start();
        ImGui.EndDisabled();
        Tip(plugin.AutoRetainer.BlocksManualRuns ? "Disabled while an AutoRetainer mode is on." :
            halted ? "Halted: clear it with Resume in the AutoTataru window header." :
            busy ? "A run is already active." : "Observe then sell on every available retainer.");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("mpMain", FontAwesomeIcon.List)) plugin.ToggleMainUi();
        Tip("AutoTataru window (lists, log).");
        ImGui.SameLine();
        if (ImGuiComponents.IconButton("mpConfig", FontAwesomeIcon.Cog)) plugin.ToggleConfigUi();
        Tip("AutoTataru settings.");

        ImGui.End();
    }

    private static void Tip(string text) { if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(text); }
}
