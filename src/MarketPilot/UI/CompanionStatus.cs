using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;

namespace MarketPilot.UI;

/// <summary>
/// The companion-plugin table from Settings > Plugins (D-052), shared with the welcome guide. Status is read from
/// Dalamud's installed-plugin list. A missing plugin gets a button to Dalamud's own windows; the player installs it there.
/// </summary>
public sealed class CompanionStatus(Plugin plugin)
{
    private IExposedPlugin[] installed = [];
    private DateTime installedAt;

    public void DrawTable(bool onlyUseful = false)
    {
        Refresh();
        using var table = ImRaii.Table("##companions", 3,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit);
        if (!table.Success) return;
        ImGui.TableSetupColumn("Plugin", ImGuiTableColumnFlags.WidthFixed, 120 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 190 * ImGuiHelpers.GlobalScale);
        ImGui.TableSetupColumn("What AutoTataru uses it for", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        // The guide lists only the plugins that unlock a feature; Settings lists every companion.
        foreach (var companion in CompanionPlugins.All.Where(c => !onlyUseful || c.Needed != null))
        {
            var found = Installed(companion.InternalName);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(companion.Name);
            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            var (state, colour) = found == null ? ("Not installed", Theme.Muted)
                : found.IsLoaded ? ("Enabled", Theme.Success)
                : ("Installed, disabled", Theme.Warning);
            using (ImRaii.PushColor(ImGuiCol.Text, colour)) ImGui.TextUnformatted(state);
            if (found != null && ImGui.IsItemHovered()) ImGui.SetTooltip($"{found.Name} {found.Version}");
            if (found is { IsLoaded: true, HasConfigUi: true })
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Open##{companion.InternalName}")) found.OpenConfigUi();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip($"Open {found.Name}'s own settings.");
            }
            else if (found is { IsLoaded: false })
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Enable##{companion.InternalName}"))
                    Plugin.PluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.InstalledPlugins, found.Name);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Opens your installed plugins, where you can switch it on.");
            }
            else if (found == null)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Get it##{companion.InternalName}")) Get(companion);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(companion.Repository == null
                    ? "Opens Dalamud's plugin installer at this plugin."
                    : "Shows the three steps to install it. I open the right windows.");
            }
            ImGui.TableNextColumn();
            ImGui.TextWrapped(companion.Role);
            if (companion.Needed != null)
            {
                using var grey = ImRaii.PushColor(ImGuiCol.Text, Theme.Muted);
                ImGui.TextWrapped("Needed by: " + companion.Needed);
            }
            if (found == null && getting == companion.InternalName && companion.Repository != null) DrawSteps(companion, companion.Repository);
        }
    }

    /// <summary>The missing plugin whose install steps are shown under its row.</summary>
    private string? getting;

    /// <summary>Dalamud's own list needs only the installer. A plugin from its author's list needs that list added first.</summary>
    private void Get(CompanionPlugins.Companion companion)
    {
        if (companion.Repository == null) OpenInstaller(companion);
        else getting = getting == companion.InternalName ? null : companion.InternalName;
    }

    /// <summary>
    /// Adding a plugin list and installing from it stay the player's own clicks in Dalamud, which shows its warning about
    /// plugins from outside its own list there (D-133).
    /// </summary>
    private static void DrawSteps(CompanionPlugins.Companion companion, string repository)
    {
        using var id = ImRaii.PushId(companion.InternalName);
        ImGui.TextWrapped($"{companion.Name} comes from its author's own plugin list, not Dalamud's:");
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(repository);
        if (ImGui.Button("1. Copy the address and open settings"))
        {
            ImGui.SetClipboardText(repository);
            Plugin.PluginInterface.OpenDalamudSettingsTo(SettingsOpenKind.Experimental);
        }
        ImGui.TextWrapped("2. Under Custom Plugin Repositories, paste it in the empty box, press +, then save.");
        if (ImGui.Button("3. Open the installer")) OpenInstaller(companion);
        ImGui.TextWrapped("Press Install there. This page notices when it is ready.");
    }

    private static void OpenInstaller(CompanionPlugins.Companion companion) =>
        Plugin.PluginInterface.OpenPluginInstallerTo(PluginInstallerOpenKind.AllPlugins, companion.Name);

    /// <summary>Features the user switched on that cannot work without a plugin they do not have loaded.</summary>
    public void DrawMissing()
    {
        Refresh();
        if (plugin.Settings.Selling.DuringAutoRetainerRetainers && !Loaded("AutoRetainer"))
            Missing("Sell during AutoRetainer is on, but AutoRetainer is not loaded: no turn will ever be handed over.");
        // Any route that travels needs both (M18e, D-123): the manual ticked-worlds run that this switch once meant is gone.
        if (plugin.Settings.Buying.CrossWorld)
        {
            if (!Loaded("Lifestream")) Missing("Routes are limited to ticked worlds, but Lifestream is not loaded: a route that travels will refuse to start.");
            if (!Loaded("vnavmesh")) Missing("Routes are limited to ticked worlds, but vnavmesh is not loaded: a route that travels will refuse to start.");
        }
    }

    public bool Loaded(string internalName) => Installed(internalName) is { IsLoaded: true };

    private void Refresh()
    {
        if (DateTime.UtcNow - installedAt <= TimeSpan.FromSeconds(2)) return;
        installed = Plugin.PluginInterface.InstalledPlugins.ToArray();
        installedAt = DateTime.UtcNow;
    }

    private IExposedPlugin? Installed(string internalName) =>
        installed.FirstOrDefault(p => string.Equals(p.InternalName, internalName, StringComparison.OrdinalIgnoreCase));

    private static void Missing(string text)
    {
        using var red = ImRaii.PushColor(ImGuiCol.Text, Theme.Danger);
        ImGui.TextWrapped("! " + text);
    }
}
