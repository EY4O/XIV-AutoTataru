using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using MarketPilot.Core.Onboarding;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;
using MarketPilot.Game;

namespace MarketPilot.UI;

/// <summary>
/// The welcome guide (M14, D-102), in Tataru's own voice. It only ever changes the settings the player clicks, shown
/// inline and locked during runs like Settings; it never starts a run, buys or sells. Pages: the welcome, nine guided
/// steps, a one-page quick setup and the glossary. Progress is saved so the guide resumes where it was left.
/// </summary>
public sealed class WelcomeWindow : ThemedWindow
{
    private const int Steps = 9;
    private readonly Plugin plugin;
    private readonly HotkeyField hotkeys;
    private readonly CompanionStatus companions;
    private string page = "welcome";
    private string back = "welcome";

    public WelcomeWindow(Plugin plugin) : base("Welcome to AutoTataru###MarketPilotWelcome", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        hotkeys = new HotkeyField(plugin);
        companions = new CompanionStatus(plugin);
        Size = new Vector2(720, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(620, 520), MaximumSize = new Vector2(1100, 1200) };
    }

    private OnboardingState State => plugin.Configuration.Onboarding;

    /// <param name="at">A page to open at; otherwise the page it was left on, or the welcome.</param>
    public void Open(string? at = null)
    {
        page = at ?? (State.CompletedAt == null && State.Page.Length > 0 ? State.Page : "welcome");
        State.GuideOpenedAt ??= DateTimeOffset.UtcNow;
        plugin.MarkDirty();
        IsOpen = true;
    }

    public override void OnClose()
    {
        hotkeys.Cancel();
        if (page != "glossary") State.Page = page;
        plugin.MarkDirty();
    }

    private void Go(string to)
    {
        hotkeys.Cancel();
        if (to == "glossary") back = page;
        page = to;
        if (to != "glossary") State.Page = to;
        plugin.MarkDirty();
    }

    public override void Draw()
    {
        switch (page)
        {
            case "welcome": DrawWelcome(); break;
            case "quick": Framed(DrawQuick, "Quick setup", null); break;
            case "glossary": Framed(DrawGlossary, "Words I use", null); break;
            default:
                var step = int.TryParse(page, out var n) ? Math.Clamp(n, 1, Steps) : 1;
                Framed(() => DrawStep(step), StepTitle(step), step);
                break;
        }
    }

    // ---------------------------------------------------------------- welcome

    private void DrawWelcome()
    {
        ImGuiHelpers.ScaledDummy(4);
        Portrait(150);
        ImGuiHelpers.ScaledDummy(6);
        Centered("Welcome! I'm Tataru.", Theme.AccentText);
        ImGuiHelpers.ScaledDummy(2);
        Paragraph("The Scions' receptionist, accountant and, as of today, your market board assistant. Leave the " +
                  "haggling to me! Here's what I can do for you:");
        ImGuiHelpers.ScaledDummy(2);
        Bullet("Sell for you", "I list and reprice your retainers' wares against the live market board, and never " +
               "below the lowest price you'll accept.");
        Bullet("Shop for you", "I buy what you need across your data centre, within budgets you choose. A whole Teamcraft " +
               "list, even!");
        Bullet("Explain myself", "Every decision I make, and why, goes into my Decision Log.");
        ImGuiHelpers.ScaledDummy(6);
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success))
            Centered("Nothing happens until you press a button, and STOP always works.");
        ImGuiHelpers.ScaledDummy(10);

        const string guided = "Show me around (recommended)", quick = "Quick setup", later = "Not now";
        var style = ImGui.GetStyle();
        var width = new[] { guided, quick, later }.Sum(l => ImGui.CalcTextSize(l).X + style.FramePadding.X * 2) +
                    style.ItemSpacing.X * 2;
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2) + ImGui.GetCursorPosX());
        if (Theme.PrimaryButton(guided)) Go("1");
        Tip("Nine short pages. Each explains one thing and lets you set it on the spot. Skip anything you like.");
        ImGui.SameLine();
        if (ImGui.Button(quick)) Go("quick");
        Tip("For experienced players: the essentials on one page.");
        ImGui.SameLine();
        if (ImGui.Button(later)) IsOpen = false;
        ImGuiHelpers.ScaledDummy(6);
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
            Centered("You can reopen me any time from About, or with /taru welcome.");
    }

    // ---------------------------------------------------------------- frame shared by the other pages

    private void Framed(Action body, string title, int? step)
    {
        if (step is { } n)
        {
            ImGui.ProgressBar(n / (float)Steps, new Vector2(-1, 6 * ImGuiHelpers.GlobalScale), "");
            ImGui.TextDisabled($"Step {n} of {Steps}");
        }
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y * 2;
        using (var child = ImRaii.Child("##welcomeBody", new Vector2(0, -footer)))
        {
            if (child.Success)
            {
                using (var header = ImRaii.Table("##welcomeHeader", 2, ImGuiTableFlags.None))
                {
                    if (header.Success)
                    {
                        ImGui.TableSetupColumn("##portrait", ImGuiTableColumnFlags.WidthFixed, 76 * ImGuiHelpers.GlobalScale);
                        ImGui.TableSetupColumn("##title", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableNextColumn();
                        Portrait(68, centre: false);
                        ImGui.TableNextColumn();
                        ImGuiHelpers.ScaledDummy(14);
                        using (ImRaii.PushColor(ImGuiCol.Text, Theme.AccentText)) ImGui.TextUnformatted(title);
                    }
                }
                ImGui.Separator();
                ImGuiHelpers.ScaledDummy(2);
                if (plugin.RunActive)
                {
                    using var yellow = ImRaii.PushColor(ImGuiCol.Text, Theme.Warning);
                    ImGui.TextWrapped("I'm busy with a run right now, so settings are locked until it ends. You can still read on!");
                    ImGuiHelpers.ScaledDummy(2);
                }
                body();
            }
        }
        ImGui.Separator();
        Footer(step);
    }

    private void Footer(int? step)
    {
        if (page == "glossary")
        {
            if (ImGui.Button("Back")) Go(back);
            return;
        }
        if (ImGui.Button("Glossary")) Go("glossary");
        Tip("Every word I use, explained.");
        ImGui.SameLine();
        if (ImGui.Button("Close")) IsOpen = false;
        Tip("I'll remember where we were.");

        var style = ImGui.GetStyle();
        string[] labels = step switch
        {
            null => ["Done"],
            1 => ["Skip step", "Next"],
            Steps => ["Back", "Finish"],
            _ => ["Back", "Skip step", "Next"],
        };
        var width = labels.Sum(l => ImGui.CalcTextSize(l).X + style.FramePadding.X * 2) + style.ItemSpacing.X * (labels.Length - 1);
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - width));
        foreach (var label in labels)
        {
            if (label != labels[0]) ImGui.SameLine();
            // Moving forward is the page's main action (D-111).
            if (!(label is "Next" or "Finish" or "Done" ? Theme.PrimaryButton(label) : ImGui.Button(label))) continue;
            switch (label)
            {
                case "Back": Go((step!.Value - 1).ToString()); break;
                case "Skip step":
                case "Next": Go((step!.Value + 1).ToString()); break;
                case "Finish":
                case "Done": Finish(); break;
            }
        }
    }

    private void Finish()
    {
        State.CompletedAt ??= DateTimeOffset.UtcNow;
        State.Page = "";
        State.ChecklistHidden = false;
        plugin.Decisions.Record("Welcome", "Completed", "Welcome guide finished; the getting-started checklist is in the main window.");
        plugin.MarkDirty();
        IsOpen = false;
        plugin.ShowMainWindow();
    }

    // ---------------------------------------------------------------- guided steps

    private static string StepTitle(int step) => step switch
    {
        1 => "Staying in control",
        2 => "Helpers I work with",
        3 => "How I sell",
        4 => "Your pricing style",
        5 => "How I shop",
        6 => "Shopping on other worlds",
        7 => "Letting me run",
        8 => "Finding your way around",
        _ => "You're all set!",
    };

    private void DrawStep(int step)
    {
        switch (step)
        {
            case 1: StepControl(); break;
            case 2: StepHelpers(); break;
            case 3: StepSelling(); break;
            case 4: StepPricing(); break;
            case 5: StepBuying(); break;
            case 6: StepTravel(); break;
            case 7: StepRunning(); break;
            case 8: StepTour(); break;
            default: StepDone(); break;
        }
    }

    private void StepControl()
    {
        Paragraph("First, the most important button: STOP. It's in the header of my window, and \"/taru stop\" works " +
                  "anywhere. Press it and I halt at once: I stop clicking, and nothing I was doing is tried again.");
        Paragraph("I'll show \"Halted\" until you press Resume, so you always get a chance to look around first.");
        ImGuiHelpers.ScaledDummy(2);
        Setting("Emergency stop hotkey", "A key combination that halts me from anywhere, even with my window closed.",
            () => Hotkey("Emergency stop", plugin.Settings.Selling.EmergencyStopHotkey,
                h => plugin.Settings.Selling.EmergencyStopHotkey = h));
        ImGuiHelpers.ScaledDummy(2);
        Paragraph("I also pace myself, waiting about two seconds between actions the way a careful player would.");
        Why("Automation should never get ahead of you. When I halt, every window stays exactly as it was, so you can " +
            "see where I stopped. And if I ever can't confirm a purchase or a listing went through, I stop and tell " +
            "you rather than guess.");
    }

    private void StepHelpers()
    {
        Paragraph("I can sell and buy on your own world all by myself. A few other plugins let me do more. None of " +
                  "them is required, and I never install or change them.");
        ImGuiHelpers.ScaledDummy(2);
        companions.DrawTable(onlyUseful: true);
        ImGuiHelpers.ScaledDummy(2);
        Paragraph("Missing one? Press Get it and I'll open the right windows; you make the final click. " +
                  "Settings > Plugins shows a few more that pair nicely with me.");
        Why("AutoRetainer lets me sell while it does its rounds. Lifestream takes us to other worlds, and vnavmesh " +
            "walks us to the market board when we arrive. Without them I simply stay on your world.");
    }

    private void StepSelling()
    {
        Paragraph("When you visit a retainer, I check the live market for every item on your Sell List. I price just " +
                  "below the cheapest competitor (that's the undercut), but never below the floor, the lowest " +
                  "price I'll list at. I work the floor out myself from recent sales, unless you type your own.");
        Example("Say the cheapest Caramel Popcorn is 2,999 gil and the floor is 2,800. I'd list at 2,998. If " +
                "someone drops to 2,750, I stay at 2,800 rather than follow them down.");

        // Short and scannable (user layout 2026-09-24): three ways to add, the hotkey with its three steps, then the switch.
        Subheading("Adding items to the Sell List");
        Bullet("Context menu", "right-click an item > AutoTataru: Add to sell list");
        Bullet("Chat command", "hover an item and type /taru add");
        Bullet("Hotkey", "hover an item and press your keybind");
        ImGuiHelpers.ScaledDummy(2);
        Setting("Add hotkey", "Hover an item and press this to add it to your Sell List, like /taru add. Also in " +
                "Settings > Hotkeys.",
            () => Hotkey("Add hovered item", plugin.Settings.Selling.AddHoveredItemHotkey,
                h => plugin.Settings.Selling.AddHoveredItemHotkey = h));
        Numbered(1, "Assign", "click Set and choose an unused key combo (Esc to cancel).");
        Numbered(2, "Add", "hover over an item in your inventory or a retainer's, then press the hotkey.");
        Numbered(3, "Review", "optional: type your own Min price in the Sell List for anything with a price you won't go below.");
        ImGuiHelpers.ScaledDummy(2);

        // Worded as an acknowledgement: this is where the player agrees to how selling works (user request 2026-09-24).
        Setting("I understand, let me sell", "The master switch for selling. With it off, I only watch.",
            () => ToggleWithMark("##welcomeSelling", plugin.Settings.Selling.SellingEnabled, v => plugin.Settings.Selling.SellingEnabled = v));
        Note("Items go on the Sell List you share across characters. To use this character's own list instead, tick " +
             "\"Hotkey adds to character list\" on the Sell List tab.");
        Why("A floor protects you from price wars and from the odd 1-gil troll listing. When I set a price I also " +
            "look at recent sales, and ignore listings far outside what things actually sell for.");
    }

    private void StepPricing()
    {
        Paragraph("How eager should I be to chase a cheaper competitor? Pick a style. You can fine-tune every value " +
                  "later in Settings > Pricing.");
        ImGuiHelpers.ScaledDummy(2);
        var current = PricingPresets.Detect(plugin.Settings.Selling);
        using (ImRaii.Disabled(plugin.RunActive))
        {
            Preset(PricingPreset.Gentle, current, "Gentle",
                "I undercut by 1 gil, but only move a price when it's more than 3% off, at most once an hour. Fewer changes, a calmer market.");
            Preset(PricingPreset.Standard, current, "Standard (recommended)",
                "I undercut by 1 gil, move when a price is more than 1% off, at most every 30 minutes.");
            Preset(PricingPreset.Competitive, current, "Competitive",
                "I undercut by 1 gil and follow every move, as often as every 10 minutes. Best for busy markets.");
            Preset(PricingPreset.Custom, current, "Custom",
                "Keep your current settings exactly as they are.");
        }
        Why("Every reprice is another trip to the price window, and chasing every tiny change can start a race to the " +
            "bottom. The threshold and the wait between reprices keep me sensible.");
    }

    private void Preset(PricingPreset preset, PricingPreset current, string label, string description)
    {
        if (ImGui.RadioButton(label, current == preset) && preset != PricingPreset.Custom && current != preset)
        {
            PricingPresets.Apply(preset, plugin.Settings.Selling);
            plugin.Decisions.Record("Welcome", "Pricing style", $"{label}: undercut 1 gil, reprice threshold " +
                $"{plugin.Settings.Selling.RepriceThresholdPercent:0.##}%, {plugin.Settings.Selling.MinMinutesBetweenReprices} min between reprices.");
            plugin.MarkDirty();
        }
        using (ImRaii.PushIndent())
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
            ImGui.TextWrapped(description);
        ImGuiHelpers.ScaledDummy(2);
    }

    private void StepBuying()
    {
        var b = plugin.Settings.Buying;
        Paragraph("Put what you need on your Buy List and I'll find it. Before a trip I can compare the prices on " +
                  "every world of your data centre and plan a route. At each market board I still read the live listings and buy " +
                  "the cheapest that fit.");
        Setting("Let me buy", "The master switch for buying.", () => ToggleWithMark("##welcomeBuying", b.Enabled, v => b.Enabled = v));
        Setting("Most I may spend in one run", "Tax included. Your saved limit: no run budget goes above it.",
            () => Widgets.OptionalGil("##welcomeBudget", b.MaxSpendPerRun, v => b.MaxSpendPerRun = v ?? 0));
        if (b.Enabled && b.MaxSpendPerRun == 0)
            Note("At 0 there is no saved limit: when you press Shop I propose a budget, and you approve it for that " +
                 "one run. Buy here needs a saved limit.");
        ImGuiHelpers.ScaledDummy(2);
        Bullet("Sensible limits", $"Unless you set your own, I won't pay more than the recent median price plus " +
               $"{b.ImportMarginPercent}%, and never more than an NPC sells it for.");
        Bullet("Keeping stock", "Tick Stock on an item and I'll only top up what's missing, counting your bags, " +
               "crystals, saddlebag and retainers.");
        Bullet("Teamcraft lists", "Paste one in and I'll add its raw materials in one go.");
        Bullet("Other worlds", "With Lifestream and vnavmesh, I'll hop to cheaper worlds and walk to the board " +
               "myself. The next page sets that up.");
        Why("Budgets and ceilings are how I keep your gil safe. After every purchase I check your inventory and gil, " +
            "and if something can't be confirmed I stop and tell you. One exception you should know: if a single last " +
            "stack would complete an order, I may go over the run budget for it, once per run, and I'll tell you in " +
            "chat. You can turn that off in Settings > Buying.");
    }

    /// <summary>
    /// What world travel needs, and how a trip starts (user request 2026-09-24, D-118). Since M18e a trip starts one way,
    /// from Shop and its approval; the ticks only limit where a route may go (D-123).
    /// </summary>
    private void StepTravel()
    {
        var b = plugin.Settings.Buying;
        Paragraph("Other worlds in your data centre often sell for less. I can hop there, walk to the market board, buy, " +
                  "and move on. Here's what I need first:");
        ImGuiHelpers.ScaledDummy(2);
        Check("Lifestream", companions.Loaded("Lifestream"), "loaded", "not loaded: it takes us between worlds");
        Check("vnavmesh", companions.Loaded("vnavmesh"), "loaded", "not loaded: it walks us to the board");
        var boards = plugin.Configuration.BoardSpots.Keys.Select(ZoneName).ToArray();
        Check("A market board I know", boards.Length > 0, string.Join(", ", boards), "none yet");
        if (boards.Length == 0)
            Note("Open any city's market board once. I'll remember where it stands, and walk to the same board when " +
                 "a world visit lands in that city.");

        Subheading("How a trip starts");
        Numbered(1, "Shop", "on the Buy List, I compare every world, suggest a route and propose a run budget.");
        Numbered(2, "Approve and run", "change the budget if you like, then approve. Nothing moves until you do.");
        ImGuiHelpers.ScaledDummy(2);
        Setting("Only visit ticked worlds", "Leave it off and a route may use any world of your data centre.",
            () => ToggleWithMark("##welcomeCrossWorld", b.CrossWorld, v => b.CrossWorld = v));
        if (b.CrossWorld) WorldTicks(b);
        Setting("Return home when complete", "After any run that travelled, I take you back to your home world.",
            () => ToggleWithMark("##welcomeReturnHome", b.ReturnHome, v => b.ReturnHome = v));
        Note("Visiting another data centre? Then I buy only on the world you're on until you're home.");
        Why($"World visits are free, and I only travel to a world that saves at least {b.MinWorldSavingGil:N0} gil " +
            "(Settings > Buying). If a visit lands where I know no board, I teleport to a city whose board I know, " +
            "at the usual fee. The run budget you approve still caps every trip.");
    }

    /// <summary>
    /// The data centre's worlds to visit, the same ticks as Settings > Buying, shown once world visits are on (user
    /// request 2026-09-24). Four to a row so a whole data centre fits the guide's narrower window.
    /// </summary>
    private void WorldTicks(Core.Config.BuyingSettings b)
    {
        var worlds = Worlds.DataCentreWorlds();
        if (worlds.Length == 0) return;
        using var indent = ImRaii.PushIndent();
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
            ImGui.TextWrapped($"{(Worlds.DataCentre is { Length: > 0 } dc ? dc : "Data centre")} worlds to visit. A price " +
                              "scan's route keeps to them too; tick none to let it choose from the whole data centre.");
        using (ImRaii.Disabled(plugin.RunActive))
        using (var table = ImRaii.Table("##welcomeWorlds", 4, ImGuiTableFlags.SizingStretchSame))
        {
            if (!table.Success) return;
            foreach (var world in worlds)
            {
                ImGui.TableNextColumn();
                var ticked = b.Worlds.Contains(world.RowId);
                if (!ImGui.Checkbox(world.Name.ExtractText(), ref ticked)) continue;
                b.Worlds.Remove(world.RowId);
                if (ticked) b.Worlds.Add(world.RowId);
                plugin.MarkDirty();
            }
        }
        ImGuiHelpers.ScaledDummy(2);
    }

    /// <summary>A read-only requirement: a check or cross, the name, then what was found.</summary>
    private static void Check(string label, bool ok, string found, string missing)
    {
        Mark(ok);
        ImGui.SameLine();
        ImGui.TextUnformatted(label);
        ImGui.SameLine(260 * ImGuiHelpers.GlobalScale);
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted)) ImGui.TextWrapped(ok ? found : missing);
    }

    private static string ZoneName(uint territory) =>
        Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.PlaceName.ValueNullable?.Name.ExtractText()
            is { Length: > 0 } zone ? zone : $"territory {territory}";

    private void StepRunning()
    {
        var s = plugin.Settings.Selling;
        Paragraph("Once you're comfortable, I can keep things ticking over. Choose one way to start my selling runs:");
        ImGuiHelpers.ScaledDummy(2);
        using (ImRaii.Disabled(plugin.RunActive))
        {
            if (ImGui.RadioButton("I'll start runs myself", !s.LoopMode && !s.DuringAutoRetainerRetainers))
                SetMode(loop: false, autoRetainer: false);
            Note("Press Sell All at a summoning bell whenever you like.");
            if (ImGui.RadioButton("Sales Loop", s.LoopMode && !s.DuringAutoRetainerRetainers))
                SetMode(loop: true, autoRetainer: false);
            Note($"While you stay at the bell, I repeat Sell All every {s.MinLoopIntervalMinutes} minutes.");
            if (ImGui.RadioButton("Sell during AutoRetainer", s.DuringAutoRetainerRetainers))
                SetMode(loop: false, autoRetainer: true);
            Note("AutoRetainer hands each retainer to me after its own work. Needs AutoRetainer.");
        }
        ImGuiHelpers.ScaledDummy(4);
        Setting("Pause between my actions (ms)", "1,000 to 5,000. Longer is gentler; 2,000 is my default.",
            () => Widgets.Int("##welcomePace", plugin.Settings.ActionIntervalMilliseconds,
                v => plugin.Settings.ActionIntervalMilliseconds = v, 1000, 5000));
        Why("Sales Loop is for sitting at the bell while you do other things. With AutoRetainer, I sell only when it " +
            "visits a retainer, so the two don't trip over each other. Either way, STOP halts everything.");
    }

    private void SetMode(bool loop, bool autoRetainer)
    {
        var s = plugin.Settings.Selling;
        s.LoopMode = loop;
        s.DuringAutoRetainerRetainers = autoRetainer;
        if (loop) s.SellingEnabled = true; // the quick bar's Sales Loop turns selling on too
        // AutoRetainer passes are about an hour apart; a two-hour snapshot keeps every retainer's turn a selling turn.
        if (autoRetainer) s.SnapshotReuseMinutes = Math.Max(s.SnapshotReuseMinutes, 120);
        plugin.Decisions.Record("Welcome", "Run mode", loop ? "Sales Loop" : autoRetainer ? "Sell during AutoRetainer" : "Manual");
        plugin.MarkDirty();
    }

    private void StepTour()
    {
        Paragraph("Here's where everything lives in my window:");
        foreach (var (tab, text) in GettingStarted.TabTips) Bullet(tab, text);
        ImGuiHelpers.ScaledDummy(2);
        Paragraph("Settings (the cog in my header) has Selling, Pricing, Automation, Buying, Hotkeys and Plugins. " +
                  "Hover any (?) and I'll explain it.");
        ImGuiHelpers.ScaledDummy(2);
        Paragraph("Commands you can type in chat:");
        foreach (var (command, text) in Commands) Bullet(command, text);
    }

    private static readonly (string, string)[] Commands =
    [
        ("/taru", "open my window"),
        ("/taru config", "open Settings"),
        ("/taru add", "add the item under your cursor to the Sell List"),
        ("/taru sellall", "sell at every retainer, from the summoning bell"),
        ("/taru buy", "run your Buy List"),
        ("/taru stop, /taru resume", "halt me, and let me carry on"),
        ("/taru welcome", "open this guide again"),
    ];

    private void StepDone()
    {
        var s = plugin.Settings.Selling;
        var b = plugin.Settings.Buying;
        Paragraph("Here's how we've set things up. You can change any of it later.");
        ImGuiHelpers.ScaledDummy(2);
        Summary("Selling", s.SellingEnabled ? "on" : "off");
        Summary("Pricing style", PricingPresets.Detect(s).ToString());
        Summary("Buying", !b.Enabled ? "off" : b.MaxSpendPerRun > 0
            ? $"on, saved limit {b.MaxSpendPerRun:N0} gil per run" : "on, you approve a budget for each run");
        Summary("Travel", (b.CrossWorld ? "routes you approve, on ticked worlds only" : "routes you approve") +
                          (b.ReturnHome ? ", then home" : ""));
        Summary("Runs", s.DuringAutoRetainerRetainers ? "during AutoRetainer" : s.LoopMode ? "Sales Loop" : "started by you");
        Summary("Emergency stop hotkey", InputWatcher.Describe(s.EmergencyStopHotkey));
        Summary("Add to Sell List hotkey", InputWatcher.Describe(s.AddHoveredItemHotkey));
        var helpers = new[] { "AutoRetainer", "Lifestream", "vnavmesh" }.Where(companions.Loaded).ToArray();
        Summary("Helpers loaded", helpers.Length == 0 ? "none" : string.Join(", ", helpers));
        ImGuiHelpers.ScaledDummy(4);
        Paragraph("Your getting-started checklist is waiting at the top of my window, and I'll tick things off as you " +
                  "do them. Welcome aboard!");
    }

    // ---------------------------------------------------------------- quick setup and glossary

    private void DrawQuick()
    {
        var s = plugin.Settings.Selling;
        var b = plugin.Settings.Buying;
        Paragraph("The essentials, then I'll get out of your way.");
        Setting("Let me sell", "Price and list your retainers' wares at the bell.",
            () => ToggleWithMark("##quickSelling", s.SellingEnabled, v => s.SellingEnabled = v));
        Setting("Let me buy", "Run your Buy List at a market board.",
            () => ToggleWithMark("##quickBuying", b.Enabled, v => b.Enabled = v));
        Setting("Most I may spend in one run", "Tax included. At 0, I ask you to approve a budget for each run.",
            () => Widgets.OptionalGil("##quickBudget", b.MaxSpendPerRun, v => b.MaxSpendPerRun = v ?? 0));
        Setting("Emergency stop hotkey", "Halts me from anywhere; /taru stop always works too.",
            () => Hotkey("Emergency stop", s.EmergencyStopHotkey, h => s.EmergencyStopHotkey = h));
        ImGuiHelpers.ScaledDummy(4);
        companions.DrawTable(onlyUseful: true);
        ImGuiHelpers.ScaledDummy(2);
        Paragraph("Pricing and automation live in Settings, and the Glossary below explains any word I use.");
    }

    private void DrawGlossary()
    {
        foreach (var (term, text) in Glossary)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.AccentText)) ImGui.TextUnformatted(term);
            using (ImRaii.PushIndent()) ImGui.TextWrapped(text);
            ImGuiHelpers.ScaledDummy(2);
        }
    }

    internal static readonly (string, string)[] Glossary =
    [
        ("Floor (minimum price)", "The lowest price I'll list an item at, whatever the competition does. Type your own, or leave it " +
            "empty and I work it out each run: 20% under what the item has been selling for, and never less than an NPC would pay you."),
        ("Undercut", "How far below the cheapest competitor I price: 1 gil unless you choose otherwise."),
        ("Reprice threshold", "How far off a listing's price must be before I move it. Small wobbles aren't worth a trip to the price window."),
        ("Minutes between reprices", "How long a listing I've priced is left alone before I'll move it again."),
        ("Listing cap", "The most listings of one item I'll keep up across all your retainers at once."),
        ("Run budget", "The most I'll spend in one buy run, tax included: the figure you approve after Shop, or your saved limit for " +
            "Buy here. It always caps me; the only exception is the final stack below."),
        ("Final stack over budget", "If one last stack would complete an order, I may go past the run budget for it, once per run, and tell you in chat."),
        ("Automatic limits", "For items without your own limits: at most the recent median price plus a margin, never above an NPC's price, with a budget for what's still wanted."),
        ("Ceiling", "The most I'll pay per unit for an item."),
        ("Estinien mode", "An item of yours with no ceiling or no budget. Only the run budget protects your gil then. Brave!"),
        ("Overshoot", "Allowing a stack bigger than what's still wanted. Listings are whole stacks, so sometimes it's the only way to finish."),
        ("Stock level", "Keep this many on hand. I count your bags, crystals, saddlebag and retainers, and only buy the shortfall."),
        ("Route", "The worlds a price scan suggests visiting, cheapest first. Nothing moves until you approve it."),
        ("NPC price", "What a vendor sells an item for. I won't pay the market more, unless you tell me to."),
        ("Halt", "Stopped by STOP or by something unexpected. Nothing happens until you press Resume."),
        ("Decision Log", "My diary: every choice I made, and why."),
    ];

    // ---------------------------------------------------------------- small drawing helpers

    private void Portrait(float size, bool centre = true)
    {
        var path = Path.Combine(Plugin.PluginInterface.AssemblyLocation.DirectoryName ?? "", "images", "icon1.png");
        if (Plugin.TextureProvider.GetFromFile(path).GetWrapOrDefault() is not { } icon) return;
        var scaled = new Vector2(size, size) * ImGuiHelpers.GlobalScale;
        if (centre) ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - scaled.X) / 2) + ImGui.GetCursorPosX());
        ImGui.Image(icon.Handle, scaled);
    }

    /// <summary>A labelled setting on one line; locked during runs like Settings, and saved when it changes.</summary>
    private void Setting(string label, string help, Func<bool> control)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(help);
        ImGui.SameLine(260 * ImGuiHelpers.GlobalScale);
        ImGui.SetNextItemWidth(170 * ImGuiHelpers.GlobalScale);
        using (ImRaii.Disabled(plugin.RunActive))
            if (control()) plugin.MarkDirty();
    }

    private static bool Toggle(string id, bool value, Action<bool> set) => Widgets.Bool(id, value, set);

    /// <summary>
    /// A master switch followed by a green check or red cross, so on or off reads at a glance (user request
    /// 2026-09-24, D-115). The mark shows the value after this frame's click.
    /// </summary>
    private static bool ToggleWithMark(string id, bool value, Action<bool> set)
    {
        var changed = Toggle(id, value, set);
        ImGui.SameLine();
        Mark(changed ? !value : value);
        return changed;
    }

    private static void Mark(bool on)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, on ? Theme.Success : Theme.Danger))
        using (Plugin.PluginInterface.UiBuilder.IconFontHandle.Push())
            ImGui.TextUnformatted((on ? FontAwesomeIcon.Check : FontAwesomeIcon.Times).ToIconString());
    }

    private bool Hotkey(string label, Core.Config.Hotkey current, Action<Core.Config.Hotkey> set)
    {
        hotkeys.Draw(label, current, set); // saves itself when a key is captured or cleared
        return false;
    }

    private static void Summary(string label, string value)
    {
        ImGui.TextUnformatted(label);
        ImGui.SameLine(220 * ImGuiHelpers.GlobalScale);
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Success)) ImGui.TextUnformatted(value);
    }

    private static void Paragraph(string text)
    {
        ImGui.TextWrapped(text);
        ImGuiHelpers.ScaledDummy(1);
    }

    private static void Bullet(string lead, string text)
    {
        ImGui.Bullet();
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudWhite)) ImGui.TextUnformatted(lead + ":");
        ImGui.SameLine();
        ImGui.TextWrapped(text);
    }

    /// <summary>A small heading inside a page, in the accent colour like the glossary's terms.</summary>
    private static void Subheading(string text)
    {
        ImGuiHelpers.ScaledDummy(4);
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.AccentText)) ImGui.TextUnformatted(text);
    }

    /// <summary>One numbered instruction: the number in the accent, a short lead, then the detail.</summary>
    private static void Numbered(int number, string lead, string text)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.AccentText)) ImGui.TextUnformatted($"{number}.");
        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudWhite)) ImGui.TextUnformatted(lead + ":");
        ImGui.SameLine();
        ImGui.TextWrapped(text);
    }

    private static void Note(string text)
    {
        using (ImRaii.PushIndent())
        using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
            ImGui.TextWrapped(text);
        ImGuiHelpers.ScaledDummy(1);
    }

    private static void Example(string text)
    {
        using var colour = ImRaii.PushColor(ImGuiCol.ChildBg, Theme.Info * new Vector4(1, 1, 1, 0.12f));
        var height = ImGui.CalcTextSize(text, false, ImGui.GetContentRegionAvail().X - 16 * ImGuiHelpers.GlobalScale).Y +
                     ImGui.GetStyle().WindowPadding.Y * 2 + ImGui.GetTextLineHeight();
        using (var child = ImRaii.Child("##example" + text.GetHashCode(), new Vector2(0, height), true))
        {
            if (child.Success)
            {
                ImGui.TextDisabled("For example");
                ImGui.TextWrapped(text);
            }
        }
        ImGuiHelpers.ScaledDummy(2);
    }

    private static void Why(string text)
    {
        ImGuiHelpers.ScaledDummy(4);
        using var node = ImRaii.TreeNode("Why this matters");
        if (node.Success)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
                ImGui.TextWrapped(text);
    }

    private static void Centered(string text, Vector4? colour = null)
    {
        var width = Math.Min(ImGui.CalcTextSize(text).X, ImGui.GetContentRegionAvail().X);
        ImGui.SetCursorPosX(Math.Max(0, (ImGui.GetContentRegionAvail().X - width) / 2) + ImGui.GetCursorPosX());
        using (ImRaii.PushColor(ImGuiCol.Text, colour ?? default, colour != null))
            ImGui.TextWrapped(text);
    }

    private static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }
}
