using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Logging;
using MarketPilot.Core.Onboarding;

namespace MarketPilot.UI;

/// <summary>
/// The getting-started checklist and the one-time tab tips (M14, D-102), plus the welcome's first automatic opening.
/// The checklist ticks itself from events that already happen: decision-log lines for a Sell All, a price scan and a
/// buy run (queued, since some are recorded off the framework thread), and plain state for the rest.
/// </summary>
public sealed class GettingStarted
{
    private readonly Plugin plugin;
    private readonly ConcurrentQueue<ChecklistItem> events = new();
    private DateTimeOffset nextLook;

    public GettingStarted(Plugin plugin)
    {
        this.plugin = plugin;
        plugin.Decisions.Added += OnDecision;
    }

    public void Dispose() => plugin.Decisions.Added -= OnDecision;

    private void OnDecision(DecisionEntry entry)
    {
        if (Checklist.FromDecision(entry.Action, entry.Decision) is { } item) events.Enqueue(item);
    }

    /// <summary>A main-window tab the checklist's "Show me" asked for; the main window selects it once.</summary>
    public string? RequestedTab { get; set; }

    private OnboardingState State => plugin.Configuration.Onboarding;

    /// <summary>Framework thread: tick the checklist, and open the welcome once on a fresh install.</summary>
    public void Update()
    {
        var changed = false;
        while (events.TryDequeue(out var item)) changed |= State.Tick(item);
        if (DateTimeOffset.UtcNow >= nextLook)
        {
            nextLook = DateTimeOffset.UtcNow.AddSeconds(1);
            var s = plugin.Settings;
            if (s.GlobalSellList.Count > 0 || s.Characters.Values.Any(c => c.SellList.Count > 0))
                changed |= State.Tick(ChecklistItem.SellListItem);
            if (plugin.Observations.Retainers.Count > 0) changed |= State.Tick(ChecklistItem.RetainerVisited);
            if (s.Buying.Items.Count > 0) changed |= State.Tick(ChecklistItem.BuyListItem);
        }
        // A fresh install greets the player once, when they are in game and nothing is running.
        if (State.AutoOpenPending && plugin.CurrentCharacter != null && !plugin.RunActive)
        {
            State.AutoOpenPending = false;
            changed = true;
            plugin.OpenWelcome();
        }
        if (changed) plugin.MarkDirty();
    }

    public void Tick(ChecklistItem item)
    {
        if (State.Tick(item)) plugin.MarkDirty();
    }

    private static readonly (ChecklistItem Item, string Label, string Hint, string Tab)[] Items =
    [
        (ChecklistItem.SellListItem, "Add an item to your Sell List",
            "Right-click an item in your inventory and choose \"AutoTataru: Add to sell list\".", "Sell List"),
        (ChecklistItem.RetainerVisited, "Visit a retainer at a summoning bell",
            "Open a summoning bell and pick a retainer. I'll take a look at what they have listed.", "Retainers"),
        (ChecklistItem.SellAll, "Run your first Sell All",
            "At the bell's retainer list, press Sell All on the bar above it, or type /taru sellall.", "Retainers"),
        (ChecklistItem.BuyListItem, "Add something to your Buy List",
            "Search for an item on the Buy List tab, or import a Teamcraft list.", "Buy List"),
        (ChecklistItem.PriceScan, "Scan prices across your data centre",
            "Buy List > Shop. I'll show where each item is cheapest and what it costs. Nothing is bought.", "Buy List"),
        (ChecklistItem.BuyRun, "Complete a buy run",
            "Press Shop, then approve the route and its budget. Or press Buy here near a market board.", "Buy List"),
        (ChecklistItem.DecisionLog, "Peek into my Decision Log",
            "Every choice I make, with my reasons. Open the Decision Log tab.", "Decision Log"),
    ];

    public void DrawChecklist()
    {
        if (!State.Guiding || State.ChecklistHidden) return;
        var done = Checklist.All.Count(State.IsDone);
        using var card = Theme.Card("##gettingStartedCard", done == Items.Length ? Tone.Success : Tone.Info);
        ImGui.AlignTextToFramePadding();
        var shown = ImGui.TreeNodeEx("Getting started###gettingStarted", ImGuiTreeNodeFlags.DefaultOpen | ImGuiTreeNodeFlags.NoTreePushOnOpen);
        ImGui.SameLine();
        ImGui.ProgressBar((float)done / Items.Length, new Vector2(Widgets.Px(160), ImGui.GetFrameHeight()), $"{done} of {Items.Length}");
        ImGui.SameLine();
        if (ImGui.Button("Hide checklist"))
        {
            State.ChecklistHidden = true;
            plugin.MarkDirty();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("You can bring it back from the About tab.");
        if (!shown) return;
        // Side by side when there is room: the list below should not start halfway down the window.
        using (var table = ImRaii.Table("##steps", ImGui.GetContentRegionAvail().X < Widgets.Px(760) ? 1 : 2, ImGuiTableFlags.SizingStretchSame))
        {
            if (!table.Success) return;
            foreach (var (item, label, hint, tab) in Items)
            {
                ImGui.TableNextColumn();
                using var id = ImRaii.PushId(item.ToString());
                var ticked = State.IsDone(item);
                ImGui.AlignTextToFramePadding();
                Theme.Icon(ticked ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.Circle, ticked ? Theme.Success : Theme.Muted);
                ImGui.SameLine();
                using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted, ticked)) ImGui.TextUnformatted(label);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
                if (ticked) continue;
                ImGui.SameLine();
                if (ImGui.Button("Show me")) RequestedTab = tab;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
            }
        }
        if (done == Items.Length)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success))
                ImGui.TextWrapped("All done! You know your way around now, and I couldn't be prouder.");
    }

    /// <summary>One sentence per main tab, in Tataru's voice; also the welcome guide's tour.</summary>
    public static readonly (string Tab, string Text)[] TabTips =
    [
        ("Retainers", "Your retainers at a glance: their gil, what each has listed, and how those prices compare."),
        ("Sell List", "Everything I'm allowed to sell, and the lowest price I'll accept for each."),
        ("Buy List", "What you'd like me to buy. I'll find it cheaply and stay within your budgets."),
        ("Inventory", "What's in your bags right now. Right-click an item to add it to the Sell List."),
        ("Sale History", "Every sale I've seen: what sold, to whom, and for how much."),
        ("Decision Log", "Wondering why I did something? Every choice I make is written here, with my reasons."),
    ];

    /// <summary>The tab's one-time tip, shown to guided players until they press "Got it".</summary>
    public void DrawTip(string tab)
    {
        if (!State.Guiding || State.TipsSeen.Contains(tab)) return;
        var text = TabTips.FirstOrDefault(t => t.Tab == tab).Text;
        if (text == null) return;
        using var card = Theme.Card("##tip" + tab, Tone.Info);
        ImGui.AlignTextToFramePadding();
        Theme.Icon(FontAwesomeIcon.Lightbulb, Theme.Info);
        ImGui.SameLine();
        var button = ImGui.CalcTextSize("Got it").X + ImGui.GetStyle().FramePadding.X * 2;
        var end = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - button;
        using (ImRaii.TextWrapPos(end - ImGui.GetStyle().ItemSpacing.X)) ImGui.TextWrapped(text);
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), end));
        if (!ImGui.Button("Got it")) return;
        State.TipsSeen.Add(tab);
        plugin.MarkDirty();
    }
}
