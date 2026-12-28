using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using MarketPilot.Core.Import;

namespace MarketPilot.UI;

/// <summary>
/// Paste a Teamcraft list, review it, then import it as a Buy List group (D-088). Nothing is written until Import is
/// pressed, and imported entries arrive switched on with automatic limits (D-094).
/// </summary>
public sealed class TeamcraftImportWindow : ThemedWindow
{
    private readonly Plugin plugin;
    private string text = string.Empty;
    private string parsedText = string.Empty;
    private string groupName = string.Empty;
    private bool keepInStock = true;
    private bool removeMissing;
    private Guid? targetGroup;
    private TeamcraftText parsed = new([], []);
    private IReadOnlyList<ImportRow> rows = [];
    private readonly HashSet<int> picks = [];

    public TeamcraftImportWindow(Plugin plugin) : base("Import from Teamcraft###MarketPilotTeamcraft", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(560, 420), MaximumSize = new Vector2(1100, 1400) };
    }

    /// <param name="groupId">An existing Teamcraft group to update, or null for a new group.</param>
    public void Open(Guid? groupId)
    {
        targetGroup = groupId;
        groupName = groupId is { } id ? plugin.Settings.Buying.Groups.FirstOrDefault(g => g.Id == id)?.Name ?? "" : "";
        text = parsedText = string.Empty;
        parsed = new([], []);
        rows = [];
        picks.Clear();
        removeMissing = false;
        IsOpen = true;
    }

    public override void Draw()
    {
        var settings = plugin.Settings.Buying;
        if (targetGroup is { } id && settings.Groups.All(g => g.Id != id)) targetGroup = null;
        var target = targetGroup is { } gid ? settings.Groups.First(g => g.Id == gid) : null;

        ImGui.TextWrapped("In Teamcraft, open the list and press \"Copy as text\" on a panel (the copy icon in its " +
            "header), then paste it here. Several panels can be pasted together. Only what is still needed is copied.");
        if (target != null)
        {
            ImGui.Text($"Updating group \"{target.Name}\".");
            ImGui.SameLine();
            if (ImGui.SmallButton("Import as a new group instead")) { targetGroup = null; groupName = ""; }
        }
        else
        {
            ImGui.SetNextItemWidth(Widgets.Px(260));
            ImGui.InputTextWithHint("Group name##tcName", "e.g. Grade 8 tinctures", ref groupName, 64);
        }

        if (ImGui.Button("Paste from clipboard")) text = ImGui.GetClipboardText() ?? "";
        ImGui.SameLine();
        if (ImGui.Button("Clear")) text = "";
        ImGui.InputTextMultiline("##tcText", ref text, 65536, new Vector2(-1, 120 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale));
        if (text != parsedText) Reparse();

        ImGui.Checkbox(target == null ? "Keep in stock" : "Keep in stock (new entries only)", ref keepInStock);
        Tip(keepInStock
            ? "Each quantity is a stock level: a run buys only what you are short of."
            : "Each quantity is bought on every run, whatever you already hold.");

        if (rows.Count == 0 && parsed.Rejected.Count == 0)
        {
            ImGui.TextDisabled("Nothing pasted yet.");
            return;
        }
        var counts = rows.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count());
        ImGui.TextWrapped($"{rows.Count} item(s): {counts.GetValueOrDefault(ImportStatus.Ready)} raw materials ticked, " +
            $"{counts.GetValueOrDefault(ImportStatus.Craftable)} craftable left unticked, " +
            $"{counts.GetValueOrDefault(ImportStatus.NotMarketable)} not marketable, " +
            $"{counts.GetValueOrDefault(ImportStatus.Unknown)} unknown" +
            (counts.GetValueOrDefault(ImportStatus.TooMany) > 0 ? $", {counts[ImportStatus.TooMany]} over 9,999" : "") +
            (parsed.Rejected.Count > 0 ? $"; {parsed.Rejected.Count} line(s) not understood." : "."));

        var changes = BuyImport.Plan(settings, targetGroup, rows.Where((_, i) => picks.Contains(i)));
        var byItem = changes.Where(c => c.Kind != ChangeKind.Remove).ToDictionary(c => c.ItemId);
        var removals = changes.Where(c => c.Kind == ChangeKind.Remove).ToList();
        var footer = ImGui.GetFrameHeightWithSpacing() * 2 + (removals.Count > 0 ? ImGui.GetFrameHeightWithSpacing() : 0) +
                     (parsed.Rejected.Count > 0 ? ImGui.GetFrameHeightWithSpacing() : 0);
        using (var child = ImRaii.Child("##tcPreview", new Vector2(0, -footer)))
        {
            if (child.Success) DrawPreview(byItem);
        }

        if (parsed.Rejected.Count > 0)
        {
            using var node = ImRaii.TreeNode($"Lines not understood ({parsed.Rejected.Count})###tcRejected");
            if (node.Success) foreach (var line in parsed.Rejected) ImGui.TextDisabled(line);
        }
        if (removals.Count > 0)
        {
            ImGui.Checkbox($"Remove {removals.Count} entr{(removals.Count == 1 ? "y" : "ies")} no longer in this list", ref removeMissing);
            Tip(string.Join(", ", removals.Select(r => r.Name)));
        }

        var blocked = plugin.RunActive ? "A run is active; import when it ends."
            : changes.Count(c => c.Kind != ChangeKind.Remove) == 0 && !(removeMissing && removals.Count > 0) ? "Tick at least one item."
            : target == null && groupName.Trim().Length == 0 ? "Name the group first."
            : null;
        using (ImRaii.Disabled(blocked != null))
        {
            if (Theme.PrimaryButton(target == null ? "Import" : "Update group")) Import(changes);
        }
        if (blocked != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(blocked);
        ImGui.SameLine();
        ImGui.TextDisabled("New entries arrive switched on with automatic limits; the run budget bounds every run.");
    }

    private void DrawPreview(Dictionary<uint, ImportChange> byItem)
    {
        using var table = ImRaii.Table("##tcItems", 6, ImGuiTableFlags.RowBg | Widgets.TableLines |
            ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingStretchProp);
        if (!table.Success) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Import", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(58));
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty.", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(60));
        ImGui.TableSetupColumn("Panel", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(110));
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(130));
        ImGui.TableSetupColumn("Change", ImGuiTableColumnFlags.WidthFixed, Widgets.Px(110));
        ImGui.TableHeadersRow();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            using var id = ImRaii.PushId(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (ImRaii.Disabled(!row.Importable))
            {
                var on = picks.Contains(i);
                if (ImGui.Checkbox("##pick", ref on)) { if (on) picks.Add(i); else picks.Remove(i); }
            }
            ImGui.TableNextColumn();
            if (row.ItemId != 0) Widgets.ItemIcon(plugin, row.ItemId);
            ImGui.TextUnformatted(row.Name);
            ImGui.TableNextColumn(); Widgets.Number(row.Quantity.ToString("N0"));
            ImGui.TableNextColumn(); ImGui.TextDisabled(row.Section ?? "—");
            ImGui.TableNextColumn();
            var (label, tone, tip) = row.Status switch
            {
                ImportStatus.Ready => ("Raw material", Tone.Success, "Has no recipe: ticked by default."),
                ImportStatus.Craftable => ("Craftable", Tone.Neutral,
                    "Has a recipe, so it is left unticked: you would normally craft it. Tick it to buy it instead."),
                ImportStatus.NotMarketable => ("Not marketable", Tone.Danger, "Cannot be bought on the market board."),
                ImportStatus.TooMany => ("Over 9,999", Tone.Danger, "A Buy List entry holds at most 9,999."),
                _ => ("Unknown name", Tone.Danger,
                    "No item has exactly this English name. Teamcraft set to another language will not match."),
            };
            Theme.Pill(label, tone);
            Tip(tip);
            ImGui.TableNextColumn();
            if (!picks.Contains(i) || !byItem.TryGetValue(row.ItemId, out var change)) { ImGui.TextDisabled("—"); continue; }
            switch (change.Kind)
            {
                case ChangeKind.Add: ImGui.Text("New"); break;
                case ChangeKind.Update: ImGui.Text($"{change.Existing!.Quantity:N0} -> {change.Quantity:N0}"); break;
                default: ImGui.TextDisabled("Unchanged"); break;
            }
        }
    }

    private void Reparse()
    {
        parsedText = text;
        parsed = TeamcraftText.Parse(text);
        rows = BuyImport.Resolve(parsed, name => plugin.Items.FindExact(name) is { } info
            ? new ItemMatch(info.Id, info.Name, info.IsMarketable, plugin.Items.IsCraftable(info.Id))
            : null);
        picks.Clear();
        for (var i = 0; i < rows.Count; i++) if (rows[i].DefaultPick) picks.Add(i);
    }

    private void Import(IReadOnlyList<ImportChange> changes)
    {
        if (plugin.RunActive) return;
        var outcome = BuyImport.Apply(plugin.Settings.Buying, targetGroup, groupName, keepInStock, changes, removeMissing,
            DateTimeOffset.UtcNow);
        plugin.MarkDirty();
        var summary = $"Group \"{outcome.Group.Name}\": {outcome.Added} added, {outcome.Updated} quantities changed, " +
                      $"{outcome.Unchanged} unchanged, {outcome.Removed} removed. New entries are on, with automatic limits.";
        plugin.Decisions.Record("BuyGroup", targetGroup == null ? "Imported from Teamcraft" : "Re-imported from Teamcraft", summary);
        Plugin.ChatGui.Print(summary, "AutoTataru", null);
        IsOpen = false;
    }

    private static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }
}
