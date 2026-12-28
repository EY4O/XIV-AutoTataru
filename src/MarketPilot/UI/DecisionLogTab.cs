using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Logging;

namespace MarketPilot.UI;

public sealed class DecisionLogTab(Plugin plugin)
{
    private static readonly string[] Shows = ["Everything", "Done", "Skipped", "Problems"];
    private string filter = string.Empty;
    private int show;

    public void Draw()
    {
        Theme.Chips("##logShow", Shows, ref show);
        ImGui.SameLine(0, Widgets.Px(16));
        ImGui.SetNextItemWidth(Widgets.Px(260));
        ImGui.InputTextWithHint("##logFilter", "Filter (action, item, decision, reason)", ref filter, 128);
        ImGui.SameLine();
        if (ImGui.Button("Clear log")) plugin.Decisions.Clear();
        ImGui.SameLine();
        ImGui.TextDisabled($"{plugin.Decisions.Count:N0} recorded");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Newest first. The log is kept in memory only and starts empty each time.");

        var entries = plugin.Decisions.Snapshot().AsEnumerable().Reverse();
        if (filter.Length > 0) entries = entries.Where(Matches);
        if (show > 0) entries = entries.Where(e => DecisionKinds.Of(e) == Wanted);
        var rows = entries.ToList();
        if (rows.Count == 0)
        {
            Theme.Empty(FontAwesomeIcon.ClipboardList, "Nothing here", plugin.Decisions.Count == 0
                ? "Every choice made while selling and buying is written here, with its reason."
                : "No entry matches this filter.");
            return;
        }

        var flags = ImGuiTableFlags.RowBg | Widgets.TableLines | ImGuiTableFlags.Resizable |
                                      ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp;
        using var table = ImRaii.Table("##decisionRows", 5, flags, new Vector2(0, 0));
        if (!table.Success) return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Time", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(70));
        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(110));
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(170));
        ImGui.TableSetupColumn("Decision", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(170));
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        foreach (var e in rows)
        {
            var kind = DecisionKinds.Of(e);
            ImGui.TableNextRow();
            if (kind == DecisionKind.Problem) Theme.TintRow(Tone.Danger, 0.08f);
            ImGui.TableNextColumn();
            ImGui.TextDisabled(e.Time.ToLocalTime().ToString("HH:mm:ss"));
            ImGui.TableNextColumn();
            ImGui.Text(e.Action);
            ImGui.TableNextColumn();
            ImGui.Text(e.Item ?? "");
            ImGui.TableNextColumn();
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Color(ToneOf(kind)), kind != DecisionKind.Info))
                ImGui.TextWrapped(e.Decision);
            ImGui.TableNextColumn();
            ImGui.TextWrapped(e.Reason);
        }
    }

    private DecisionKind Wanted => show switch
        { 1 => DecisionKind.Done, 2 => DecisionKind.Skipped, 3 => DecisionKind.Problem, _ => DecisionKind.Info };

    private static Tone ToneOf(DecisionKind kind) => kind switch
    {
        DecisionKind.Done => Tone.Success, DecisionKind.Skipped => Tone.Warning, DecisionKind.Problem => Tone.Danger,
        _ => Tone.Neutral,
    };

    private bool Matches(DecisionEntry e) =>
        Contains(e.Action) || Contains(e.Item) || Contains(e.Decision) || Contains(e.Reason) || Contains(e.Retainer);

    private bool Contains(string? s) => s != null && s.Contains(filter, StringComparison.OrdinalIgnoreCase);
}
