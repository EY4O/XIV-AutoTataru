using System;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;

namespace MarketPilot.UI;

/// <summary>
/// The companion-plugin table from Settings > Plugins (D-052), shared with the welcome guide. Status is read from
/// Dalamud's installed-plugin list; nothing is installed, changed or inspected.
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
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 150 * ImGuiHelpers.GlobalScale);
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
            ImGui.TableNextColumn();
            ImGui.TextWrapped(companion.Role);
            if (companion.Needed != null)
            {
                using var grey = ImRaii.PushColor(ImGuiCol.Text, Theme.Muted);
                ImGui.TextWrapped("Needed by: " + companion.Needed);
            }
        }
    }

    /// <summary>Features the user switched on that cannot work without a plugin they do not have loaded.</summary>
    public void DrawMissing()
    {
        Refresh();
        if (plugin.Settings.Selling.DuringAutoRetainerRetainers && !Loaded("AutoRetainer"))
            Missing("Sell during AutoRetainer is on, but AutoRetainer is not loaded: no turn will ever be handed over.");
        if (plugin.Settings.Buying.CrossWorld)
        {
            if (!Loaded("Lifestream")) Missing("Cross-world buying is on, but Lifestream is not loaded: a buy run will refuse to start.");
            if (!Loaded("vnavmesh")) Missing("Cross-world buying is on, but vnavmesh is not loaded: a buy run will refuse to start.");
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
