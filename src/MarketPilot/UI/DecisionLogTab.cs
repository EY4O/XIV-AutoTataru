using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Logging;

namespace MarketPilot.UI;

public sealed class DecisionLogTab(Plugin plugin)
{
    private string filter = string.Empty;

    public void Draw()
    {
        ImGui.SetNextItemWidth(260);
        ImGui.InputTextWithHint("##logFilter", "Filter (action, item, decision, reason)", ref filter, 128);
        ImGui.SameLine();
        if (ImGui.Button("Clear log")) plugin.Decisions.Clear();
        ImGui.SameLine();
        ImGui.TextDisabled($"{plugin.Decisions.Count} entries (newest first, in memory only)");

        var entries = plugin.Decisions.Snapshot().AsEnumerable().Reverse();
        if (filter.Length > 0) entries = entries.Where(Matches);

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable |
                                      ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp;
        using var table = ImRaii.Table("##decisionLog", 5, flags, new Vector2(0, 0));
        if (!table.Success) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthFixed, 160);
        ImGui.TableSetupColumn("Decision", ImGuiTableColumnFlags.WidthFixed, 150);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        foreach (var e in entries)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text(e.Time.ToLocalTime().ToString("HH:mm:ss"));
            ImGui.TableNextColumn();
            ImGui.Text(e.Action);
            ImGui.TableNextColumn();
            ImGui.Text(e.Item ?? "");
            ImGui.TableNextColumn();
            ImGui.Text(e.Decision);
            ImGui.TableNextColumn();
            ImGui.TextWrapped(e.Reason);
        }
    }

    private bool Matches(DecisionEntry e) =>
        Contains(e.Action) || Contains(e.Item) || Contains(e.Decision) || Contains(e.Reason) || Contains(e.Retainer);

    private bool Contains(string? s) => s != null && s.Contains(filter, StringComparison.OrdinalIgnoreCase);
}
