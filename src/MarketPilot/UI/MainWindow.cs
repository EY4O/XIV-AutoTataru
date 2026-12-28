using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace MarketPilot.UI;

/// <summary>Tabbed main window. Tab layout inspired by Allagan Market (ideas only, D-007).</summary>
public sealed class MainWindow : ThemedWindow
{
    private readonly Plugin plugin;
    private readonly SellListTab sellList;
    private readonly DecisionLogTab decisionLog;
    private readonly MarketTabs marketTabs;
    private readonly BuyListTab buyList;
    private bool selectSellListTab;

    public MainWindow(Plugin plugin) : base("AutoTataru###MarketPilotMain")
    {
        this.plugin = plugin;
        sellList = new SellListTab(plugin);
        decisionLog = new DecisionLogTab(plugin);
        marketTabs = new MarketTabs(plugin);
        buyList = new BuyListTab(plugin);
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(760, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void ShowSellListAndSelect(Guid itemId, bool characterList)
    {
        IsOpen = true;
        selectSellListTab = true;
        sellList.Select(itemId, characterList);
    }

    /// <summary>Opens the window on the Buy List, for /taru shop (M18e, D-123).</summary>
    public void ShowBuyList()
    {
        IsOpen = true;
        selectBuyListTab = true;
    }

    private bool selectBuyListTab;

    public override void Draw()
    {
        using (Theme.Card("##header")) DrawStatusBar();
        var guide = plugin.GettingStarted;
        guide.DrawChecklist();

        var tabRow = ImGui.GetCursorPos();
        using (var tabs = ImRaii.TabBar("##mainTabs"))
        {
            if (tabs.Success) DrawTabs(guide);
        }
        DrawSupport(tabRow);
    }

    private const string PatreonUrl = "https://www.patreon.com/Looneth";
    private const string KoFiUrl = "https://ko-fi.com/looneth";
    private float supportWidth;

    /// <summary>
    /// The support button at the right end of the tab row, in the accent (user request 2026-09-24; the idea is
    /// AutoRetainer's). Left click opens Patreon and right click Ko-fi, the links on the plugin site. Drawn after the
    /// tab bar over its empty right end; its width is measured once drawn, so it sits flush from the next frame.
    /// </summary>
    private void DrawSupport(Vector2 tabRow)
    {
        ImGui.SetCursorPos(new Vector2(Math.Max(tabRow.X, ImGui.GetWindowContentRegionMax().X - supportWidth), tabRow.Y));
        if (Theme.AccentIconButtonWithText(FontAwesomeIcon.Heart, "Patreon / Ko-fi")) OpenLink(PatreonUrl);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) OpenLink(KoFiUrl);
        supportWidth = ImGui.GetItemRectSize().X;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("If AutoTataru has saved or earned you some gil, please consider supporting her developer.\n\n" +
                             "Left click: Patreon\nRight click: Ko-fi");
    }

    private void OpenLink(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { plugin.Decisions.Record("Open link", "Failed", ex.Message); }
    }

    private void DrawTabs(GettingStarted guide)
    {
        // A tab asked for by the Sell List editor jump or the checklist's "Show me" is selected once.
        var requested = selectSellListTab ? "Sell List" : selectBuyListTab ? "Buy List" : guide.RequestedTab;
        selectSellListTab = false;
        selectBuyListTab = false;
        guide.RequestedTab = null;
        ImGuiTabItemFlags Flags(string tab) => tab == requested ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;

        // Order chosen by the user 2026-09-22. Each tab opens with its one-time tip for guided players (D-102). Only the
        // tab's own content scrolls: the header, and STOP with it, always stays in view (D-132).
        void Tab(string name, Action draw)
        {
            using var tab = ImRaii.TabItem(name, Flags(name));
            if (!tab.Success) return;
            using var body = ImRaii.Child("##body" + name);
            if (!body.Success) return;
            guide.DrawTip(name);
            draw();
        }
        Tab("Retainers", marketTabs.DrawRetainers);
        Tab("Sell List", sellList.Draw);
        Tab("Buy List", buyList.Draw);
        Tab("Inventory", marketTabs.DrawInventory);
        Tab("Sale History", marketTabs.DrawHistory);
        Tab("Decision Log", () => { guide.Tick(Core.Onboarding.ChecklistItem.DecisionLog); decisionLog.Draw(); });
        Tab("About", DrawAbout);
    }

    /// <summary>
    /// The welcome guide's home for everyone, and its only entry for players who installed before it existed (D-102):
    /// "Welcome guide (new!)" until they open it once, the glossary, and a way back to a hidden checklist.
    /// </summary>
    private void DrawGuideButtons()
    {
        var state = plugin.Configuration.Onboarding;
        var isNew = !state.FreshInstall && state.GuideOpenedAt == null;
        var guideLabel = isNew ? "Welcome guide (new!)" : "Welcome guide";
        var showChecklist = state.Guiding && state.ChecklistHidden;
        string[] labels = showChecklist ? [guideLabel, "Glossary", "Show checklist"] : [guideLabel, "Glossary"];
        var style = ImGui.GetStyle();
        var width = labels.Sum(l => ImGui.CalcTextSize(l).X + style.FramePadding.X * 2) + style.ItemSpacing.X * (labels.Length - 1);
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2) + ImGui.GetCursorPosX());
        // A guide nobody has opened yet is the thing to press here (D-102, D-111).
        if (isNew ? Theme.PrimaryButton(guideLabel) : ImGui.Button(guideLabel)) plugin.OpenWelcome();
        Tip("A friendly tour of everything AutoTataru does, with the settings to match. /taru welcome opens it too.");
        ImGui.SameLine();
        if (ImGui.Button("Glossary")) plugin.OpenWelcome("glossary");
        Tip("Every word Tataru uses, explained.");
        if (!showChecklist) return;
        ImGui.SameLine();
        if (ImGui.Button("Show checklist"))
        {
            state.ChecklistHidden = false;
            plugin.MarkDirty();
        }
    }

    /// <summary>
    /// About tab, user layout 2026-09-22: centred title, tagline, icon, and the Repo and Source Code links. The KoFi
    /// button was removed 2026-09-24 (user request); support lives on the tab row's Patreon / Ko-fi button.
    /// </summary>
    private void DrawAbout()
    {
        ImGui.Spacing();
        Centered($"{Plugin.PluginInterface.Manifest.Name} - {Plugin.PluginInterface.Manifest.AssemblyVersion}");
        CenteredDisabled("A Scions' ever-resourceful receptionist and merchant.");
        IconGap();

        // Same file Dalamud shows in the plugin list (images/icon.png next to the DLL).
        var iconPath = Path.Combine(Plugin.PluginInterface.AssemblyLocation.DirectoryName ?? "", "images", "icon.png");
        var icon = Plugin.TextureProvider.GetFromFile(iconPath).GetWrapOrDefault();
        if (icon != null)
        {
            var size = new Vector2(128, 128) * ImGuiHelpers.GlobalScale;
            ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - size.X) / 2) + ImGui.GetCursorPosX());
            ImGui.Image(icon.Handle, size);
        }
        IconGap();
        DrawGuideButtons();
        IconGap();

        // Where each About button leads (user request 2026-09-24: Repo and Source Code linked, Carrd removed).
        (string Label, string Url, string Tip)[] links =
        [
            ("Repo", RepoUrl, "Looneth's plugin repository: install and update AutoTataru through Dalamud."),
            ("Source Code", SourceUrl, "AutoTataru's source on GitHub, licensed under the AGPL-3.0."),
        ];
        var style = ImGui.GetStyle();
        var width = links.Sum(l => ImGui.CalcTextSize(l.Label).X + style.FramePadding.X * 2) + style.ItemSpacing.X * (links.Length - 1);
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2) + ImGui.GetCursorPosX());

        for (var i = 0; i < links.Length; i++)
        {
            if (i > 0) ImGui.SameLine();
            if (ImGui.Button(links[i].Label)) OpenLink(links[i].Url);
            Tip($"{links[i].Tip}\n{links[i].Url}");
        }
    }

    private const string RepoUrl = "https://xiv.eternalpose.io/";
    private const string SourceUrl = "https://github.com/EY4O/XIV-AutoTataru";

    /// <summary>Extra vertical space around the About icon.</summary>
    private static void IconGap() => ImGui.Dummy(new Vector2(0, 16 * ImGuiHelpers.GlobalScale));

    private static void Centered(string text)
    {
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X) / 2) + ImGui.GetCursorPosX());
        ImGui.Text(text);
    }

    private static void CenteredDisabled(string text)
    {
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X) / 2) + ImGui.GetCursorPosX());
        ImGui.TextDisabled(text);
    }

    private void DrawStatusBar()
    {
        var character = plugin.CurrentCharacter;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(character is { } c ? c.Name : "Not logged in");
        if (character != null)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(Plugin.PlayerState.CurrentWorld.Value.Name.ExtractText());
        }
        Gap();

        var selling = plugin.Settings.Selling.SellingEnabled;
        if (ImGui.Checkbox("Selling##headerSelling", ref selling)) { plugin.Settings.Selling.SellingEnabled = selling; plugin.MarkDirty(); }
        Tip(selling ? "Selling is on. Turning it off stops any selling run in progress." : "Selling is off; runs and AutoRetainer handoffs will not start.");
        ImGui.SameLine();
        // Locked while a run or AutoRetainer turn is active: a settings change would fail that turn (D-046).
        ImGui.BeginDisabled(plugin.RunActive);
        var autoRetainer = plugin.Settings.Selling.DuringAutoRetainerRetainers;
        if (ImGui.Checkbox("AutoRetainer##headerAutoRetainer", ref autoRetainer))
        { plugin.Settings.Selling.DuringAutoRetainerRetainers = autoRetainer; plugin.MarkDirty(); }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(plugin.RunActive ? "Locked while a run or AutoRetainer turn is active." : autoRetainer
                ? "On: after AutoRetainer finishes each retainer, AutoTataru sells on it, then hands back. " +
                  "Manual Sell All and Sales Loop are blocked while on."
                : "Off: AutoRetainer runs without AutoTataru.");
        Gap();

        // The buttons keep one place at the right edge, so STOP never moves while the status text changes; a status too
        // long for the room left is cut, with the whole of it on hover (D-132).
        var (status, detail) = Status(plugin);
        var style = ImGui.GetStyle();
        var stopGap = 24 * ImGuiHelpers.GlobalScale;
        var controls = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - headerControls;
        Theme.Pill(status, StatusTone(status), Math.Max(Theme.PillWidth("Halted"), controls - style.ItemSpacing.X - ImGui.GetCursorPosX()));
        if (detail != null) Tip(detail);
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), controls));
        var controlsStart = ImGui.GetCursorScreenPos().X;
        var busy = plugin.RetainerRuns.Running || plugin.Selling.Running || plugin.Buying.Running || plugin.CurrencyRuns.Running;
        ImGui.BeginDisabled(busy || plugin.Halt.IsHalted || plugin.AutoRetainer.BlocksManualRuns);
        if (Theme.PrimaryIconButton("headerSellAll", FontAwesomeIcon.Play)) plugin.RetainerRuns.Start();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(plugin.AutoRetainer.BlocksManualRuns ? "Sell All: disabled while an AutoRetainer mode is on." :
                plugin.Halt.IsHalted ? "Sell All: clear Halt first." : busy ? "Sell All: a run is already active." :
                "Sell All: observe, then sell on every available retainer (open the bell's retainer list first).");
        // Deliberate gap so STOP is not pressed by accident when reaching for Sell All.
        ImGui.SameLine(0, stopGap);
        if (plugin.Halt.IsHalted)
        {
            if (ImGuiComponents.IconButton("headerResume", FontAwesomeIcon.Undo)) plugin.Resume();
            Tip("Clear Halt. Inspect the game and close leftover windows first.");
        }
        else
        {
            // Always available: immediate halt is a required guardrail even when idle (e.g. a scheduled loop).
            if (Theme.DangerIconButton("headerStop", FontAwesomeIcon.Stop)) plugin.EmergencyStop("Stop button in main window");
            Tip("STOP: halt immediately.");
        }
        ImGui.SameLine();
        if (ImGuiComponents.IconButton("headerSettings", FontAwesomeIcon.Cog)) plugin.ToggleConfigUi();
        headerControls = ImGui.GetItemRectMax().X - controlsStart;
        Tip("AutoTataru settings.");

        if (plugin.AutoRetainer.BlocksManualRuns)
        {
            var mode = plugin.Settings.Selling.DuringAutoRetainerRetainers ? plugin.AutoRetainerRetainers.Status : plugin.AutoRetainer.Status;
            ImGui.TextDisabled("AutoRetainer: " + mode);
        }
    }

    /// <summary>Shared with the settings window's status strip, so both read one description of what is running.</summary>
    internal static (string Status, string? Detail) Status(Plugin plugin)
    {
        if (plugin.Halt.IsHalted) return ("Halted", plugin.Halt.Reason);
        if (plugin.AutoRetainerRetainers.Pending) return ("AutoRetainer turn", plugin.AutoRetainerRetainers.Status);
        if (plugin.AutoRetainer.Pending) return ("AutoRetainer handoff", plugin.AutoRetainer.Status);
        if (plugin.Buying.Running) return ("Running buying/travel", plugin.Buying.Status);
        if (plugin.CurrencyRuns.Running) return ("Running currency shop", plugin.CurrencyRuns.Status);
        if (plugin.RetainerRuns.Running)
            return plugin.RetainerRuns.Status.StartsWith("Next run", StringComparison.Ordinal)
                ? ("Looping — " + plugin.RetainerRuns.Status.ToLowerInvariant(), null)
                : ("Running retainers", plugin.RetainerRuns.Status);
        if (plugin.Selling.Running) return ("Running selling", plugin.Selling.Status);
        return ("Idle", null);
    }

    /// <summary>The colour of a status pill: red when halted, quiet when idle, and the accent while working (D-111).</summary>
    internal static Tone StatusTone(string status) => status switch
    {
        "Halted" => Tone.Danger,
        "Idle" => Tone.Neutral,
        _ when status.StartsWith("Looping", StringComparison.Ordinal) => Tone.Info,
        _ => Tone.Accent,
    };

    /// <summary>How wide the header's buttons were when last drawn, so they can end at the right edge.</summary>
    private float headerControls;

    private static void Gap() => ImGui.SameLine(0, 18 * ImGuiHelpers.GlobalScale);
    private static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }
}
