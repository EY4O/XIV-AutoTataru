using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;
using MarketPilot.Game;

namespace MarketPilot.UI;

/// <summary>
/// Settings grouped into tabs, with the same status strip idiom as the Retainers tab (D-051). Every row carries a
/// hover explanation, and anything a run reads is locked while one is active: changing it would trip the run's guard.
/// </summary>
public sealed class ConfigWindow : ThemedWindow
{
    private const string LockedTip = "Locked while a run or AutoRetainer turn is active.";

    private readonly Plugin plugin;
    private readonly HotkeyField hotkeys;
    private readonly CompanionStatus companions;
    private bool changed;

    public ConfigWindow(Plugin plugin) : base("AutoTataru Settings###MarketPilotConfig", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        hotkeys = new HotkeyField(plugin);
        companions = new CompanionStatus(plugin);
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(520, 440),
            MaximumSize = new Vector2(900, 1200),
        };
    }

    public override void OnClose()
    {
        hotkeys.Cancel();
    }

    public override void Draw()
    {
        changed = false;
        using (Theme.Card("##settingsHeader")) StatusStrip();
        using (var tabs = ImRaii.TabBar("##settingsTabs"))
        {
            if (tabs.Success)
            {
                Tab("Selling", DrawSelling);
                Tab("Pricing", DrawPricing);
                Tab("Automation", DrawAutomation);
                Tab("Buying", DrawBuying);
                Tab("Hotkeys", DrawHotkeys);
                Tab("Interface", DrawInterface);
                Tab("Plugins", DrawPlugins);
            }
        }
        if (changed) plugin.MarkDirty();
    }

    private static void Tab(string label, Action draw)
    {
        using var tab = ImRaii.TabItem(label);
        if (!tab.Success) return;
        using var body = ImRaii.Child("##body" + label); // the strip above, and its STOP, stay in view (D-132)
        if (!body.Success) return;
        ImGui.Spacing();
        draw();
    }

    /// <summary>What is on, what is running, and an always-available STOP: the window that changes behaviour shows it.</summary>
    private void StatusStrip()
    {
        var s = plugin.Settings.Selling;
        var (status, detail) = MainWindow.Status(plugin);
        var stop = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - stopWidth;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        ImGui.AlignTextToFramePadding();
        Theme.Pill(s.SellingEnabled ? "Selling on" : "Selling off", s.SellingEnabled ? Tone.Success : Tone.Neutral);
        ImGui.SameLine();
        Theme.Pill(s.DuringAutoRetainerRetainers ? "AutoRetainer on" : "AutoRetainer off", s.DuringAutoRetainerRetainers ? Tone.Success : Tone.Neutral);
        ImGui.SameLine();
        Theme.Pill($"Pace {plugin.Settings.ActionIntervalMilliseconds / 1000f:0.0}s", Tone.Neutral);
        ImGui.SameLine();
        Theme.Pill(status, MainWindow.StatusTone(status), Math.Max(Theme.PillWidth("Halted"), stop - gap - ImGui.GetCursorPosX()));
        if (detail != null) Tip(detail);
        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), stop));
        if (plugin.Halt.IsHalted)
        {
            if (ImGuiComponents.IconButton("configResume", FontAwesomeIcon.Undo)) plugin.Resume();
            Tip("Clear Halt. Inspect the game and close leftover windows first.");
        }
        else
        {
            // Immediate halt stays reachable from every window, even when idle (a loop may be scheduled).
            if (Theme.DangerIconButton("configStop", FontAwesomeIcon.Stop)) plugin.EmergencyStop("Stop button in settings");
            stopWidth = ImGui.GetItemRectSize().X;
            Tip("STOP: halt immediately.");
        }
        foreach (var error in s.Validate())
        {
            using var red = ImRaii.PushColor(ImGuiCol.Text, Theme.Danger);
            ImGui.TextWrapped(error);
        }
    }

    /// <summary>How wide the strip's button was when last drawn, so it can end at the right edge.</summary>
    private float stopWidth;

    private void DrawSelling()
    {
        var s = plugin.Settings.Selling;
        using (var grid = Grid("##sellingGrid"))
        {
            if (grid.Success)
            {
                changed |= Row("Selling enabled",
                    "Master switch. With it off, no run, Sell All or AutoRetainer turn will list or reprice anything.",
                    () => Widgets.Bool("##sellingEnabled", s.SellingEnabled, v => s.SellingEnabled = v));
                changed |= Row("Reuse retainer snapshots (minutes)",
                    "How long another retainer's observed listings stay trusted, so one run does not visit every " +
                    "retainer twice. 0 always re-observes: slower, always current. Listing caps and own-listing " +
                    "protection need every retainer seen recently, so a stale roster downgrades a turn to observing.",
                    () => Widgets.Int("##snapshotReuse", s.SnapshotReuseMinutes, v => s.SnapshotReuseMinutes = v, 0, 120));
                changed |= Row("Minimum free retainer slots",
                    "Skip a retainer unless at least this many of its 20 market slots are empty.",
                    () => Widgets.Int("##freeSlots", s.MinFreeSlots, v => s.MinFreeSlots = v, 0, 20));
                changed |= Row("Keep sale history (days)",
                    "How long sales stay in the Sale History tab. 0 keeps them forever; 30 keeps the last 30 days. " +
                    "Older sales are removed a few seconds after you change this, and then as they age. Removed " +
                    "sales cannot be brought back. Pricing never uses this history, so selling is unaffected.",
                    () => Widgets.Int("##historyDays", plugin.Configuration.SaleHistoryDays,
                        v => plugin.Configuration.SaleHistoryDays = v, 0, 3650), locked: false);
            }
        }
        ImGui.Spacing();
        ImGui.TextWrapped("Sell All from the quick bar or the main window header, or /taru sell with one retainer's " +
            "market already open. Main bags only; per-item minimums, caps and quality live on the Sell List tab.");
        Reset("selling", "Resets selling enabled, snapshot reuse and minimum free slots.", () =>
        {
            var d = new SellingSettings();
            s.SellingEnabled = d.SellingEnabled;
            s.SnapshotReuseMinutes = d.SnapshotReuseMinutes;
            s.MinFreeSlots = d.MinFreeSlots;
        });
    }

    private void DrawPricing()
    {
        var s = plugin.Settings.Selling;
        ImGui.TextWrapped("Prices come from live listings compared in game plus in-game sale history, with Universalis " +
            "history as a fallback. No credible history means the item is skipped; a per-item minimum or maximum you type always wins.");
        ImGui.Spacing();
        using (var grid = Grid("##pricingGrid"))
        {
            if (grid.Success)
            {
                changed |= Row("Automatic minimum price",
                    "On: a Sell List entry with no minimum price typed still sells. Each run works its floor out: 20% " +
                    "under the recent sales reference, and never so low that an NPC would have paid you more. It needs " +
                    "3 recent sales that agree, or the item is skipped and named in chat. The floor moves with the " +
                    "market, so type a minimum price for anything you will not sell below a fixed price.\n" +
                    "Off: an entry with no minimum price is skipped and logged.",
                    () => Widgets.Bool("##automaticMin", s.AutomaticMinPrice, v => s.AutomaticMinPrice = v));
                changed |= Row("Default strategy",
                    "History band: price inside a band around recent filtered sales. Ignore bulk: also discard " +
                    "large-stack dumps before choosing the ask to undercut. Per-item overrides live on the Sell List.",
                    () => Widgets.ConcreteStrategy("##strategy", s.DefaultStrategy, v => s.DefaultStrategy = v));
                changed |= Row("Default undercut mode",
                    "Flat gil is predictable at any price; Percent scales with the item's value.",
                    () => Widgets.UndercutMode("##undercutMode", s.DefaultUndercut.Mode, v => s.DefaultUndercut.Mode = v));
                changed |= Row("Default undercut amount",
                    "How far below the cheapest competing ask to price. Never goes below your per-item minimum price.",
                    () => Widgets.Decimal("##undercutAmount", s.DefaultUndercut.Amount, v => s.DefaultUndercut.Amount = v));
                changed |= Row("Recent sales considered",
                    "Sample size for the fair-value reference. Larger is steadier; smaller reacts faster to a moving market.",
                    () => Widgets.Int("##historySample", s.HistorySampleSize, v => s.HistorySampleSize = v, 3, 200));
                changed |= Row("Reprice only if change > %",
                    "How far the new price must move before an existing listing is repriced. 0% follows every " +
                    "one-gil undercut: most competitive, but each change is its own price window (nine stacks = " +
                    "nine windows, roughly 35 seconds). 1% ignores small nudges. Your minimum price still wins.",
                    () => Widgets.Decimal("##repriceThreshold", s.RepriceThresholdPercent, v => s.RepriceThresholdPercent = v));
                changed |= Row("Minimum minutes between reprices",
                    "A listing AutoTataru priced itself is left alone until this long has passed. Listings you priced " +
                    "by hand, or any it cannot recognise after a reload, are eligible straight away.",
                    () => Widgets.Int("##repriceInterval", s.MinMinutesBetweenReprices, v => s.MinMinutesBetweenReprices = v, 0, 24 * 60));
                changed |= Row("Maximum above history reference (%)",
                    "Ceiling for chasing a high market. If every ask sits far above recent sales, AutoTataru follows " +
                    "them at most this far above the reference, then stops. 100 means at most twice the reference.",
                    () => Widgets.Int("##maxAboveReference", s.MaxAboveReferencePercent, v => s.MaxAboveReferencePercent = v, 20, 1000));
                changed |= Row("Don't undercut my own listings",
                    "Stops your own stacks racing each other down. Once a competitor's ask reaches or beats your " +
                    "cheapest stack, AutoTataru follows the competitor instead of holding above it.",
                    () => Widgets.Bool("##ownListings", s.DontUndercutOwnListings, v => s.DontUndercutOwnListings = v));
            }
        }
        Reset("pricing", "Resets the automatic minimum, strategy, undercut, sample size, reprice threshold and interval, reference ceiling and own-listing protection.", () =>
        {
            var d = new SellingSettings();
            s.AutomaticMinPrice = d.AutomaticMinPrice;
            s.DefaultStrategy = d.DefaultStrategy;
            s.DefaultUndercut = d.DefaultUndercut;
            s.HistorySampleSize = d.HistorySampleSize;
            s.RepriceThresholdPercent = d.RepriceThresholdPercent;
            s.MinMinutesBetweenReprices = d.MinMinutesBetweenReprices;
            s.MaxAboveReferencePercent = d.MaxAboveReferencePercent;
            s.DontUndercutOwnListings = d.DontUndercutOwnListings;
        });
    }

    private void DrawAutomation()
    {
        var s = plugin.Settings.Selling;
        using (var grid = Grid("##automationGrid"))
        {
            if (grid.Success)
            {
                changed |= Row("Minimum action interval (ms)",
                    "Floor between game actions: menus, searches, transactions and travel starts. Confirmations may " +
                    "take longer on their own. STOP and cleanup ignore it. This is pacing, not a detection promise.",
                    () => Widgets.Int("##pace", plugin.Settings.ActionIntervalMilliseconds,
                        v => plugin.Settings.ActionIntervalMilliseconds = v, 1000, 5000));
                changed |= Row("Loop mode (repeat runs)",
                    "After a Sell All finishes, schedule the next one automatically. Cancel from the quick bar.",
                    () => Widgets.Bool("##loop", s.LoopMode, v => s.LoopMode = v));
                changed |= Row("Minutes between loops",
                    "Wait between the end of one looped run and the start of the next.",
                    () => Widgets.Int("##loopInterval", s.MinLoopIntervalMinutes, v => s.MinLoopIntervalMinutes = v, 1, 24 * 60));
                changed |= Row("Sell during AutoRetainer",
                    "At the end of each retainer AutoRetainer processes, AutoTataru opens that retainer's market, " +
                    "sells, reads its sale history and hands the menu back. It only sells when every other retainer " +
                    "was observed recently; otherwise the turn just observes. Manual Sell All and Sales Loop are " +
                    "blocked while this is on, and STOP or a failure disables it until you restart it explicitly.",
                    () => Widgets.Bool("##duringAutoRetainer", s.DuringAutoRetainerRetainers, v => s.DuringAutoRetainerRetainers = v));
                changed |= Row("Quick-action bar above the retainer list",
                    "Shows AutoRetainer, Sales Loop, Sell All, window and settings buttons above the summoning " +
                    "bell's retainer list.",
                    () => Widgets.Bool("##toolbar", plugin.Configuration.ShowRetainerToolbar,
                        v => plugin.Configuration.ShowRetainerToolbar = v), locked: false);
            }
        }
        ImGui.Spacing();
        ImGui.TextWrapped("AutoRetainer: " + plugin.AutoRetainerRetainers.Status);
        if (plugin.AutoRetainer.CleanupPending && ImGui.Button("Retry AutoRetainer cleanup")) plugin.AutoRetainer.AbortHandoff();
        if (plugin.AutoRetainerRetainers.CleanupPending && ImGui.Button("Retry AutoRetainer retainer cleanup"))
            plugin.AutoRetainerRetainers.Cleanup(false);
        Reset("automation", "Resets pacing, loop mode and interval, and the AutoRetainer toggle.", () =>
        {
            var d = new SellingSettings();
            plugin.Settings.ActionIntervalMilliseconds = new MarketPilotSettings().ActionIntervalMilliseconds;
            s.LoopMode = d.LoopMode;
            s.MinLoopIntervalMinutes = d.MinLoopIntervalMinutes;
            s.DuringAutoRetainerRetainers = d.DuringAutoRetainerRetainers;
        });
    }

    /// <summary>
    /// The look (D-111). Nothing here is read by a run, so it stays editable while one is active and never trips a
    /// run's guard.
    /// </summary>
    private void DrawInterface()
    {
        var c = plugin.Configuration;
        using (var grid = Grid("##interfaceGrid"))
        {
            if (grid.Success)
            {
                changed |= Row("Use AutoTataru theme",
                    "Dark panels, rounded corners, and one accent colour on each window's main button, the checkmarks " +
                    "and the selected tab. Off returns every AutoTataru window to Dalamud's own styling. STOP stays red " +
                    "either way.",
                    () => Widgets.Bool("##useTheme", c.UseTheme, v => c.UseTheme = v), locked: false);
                changed |= Row("Accent colour",
                    "The colour of main buttons, checkmarks, the selected tab and progress bars. Gil gold is the default.",
                    () => AccentPicker(c), locked: false);
                if (c.Accent == AccentChoice.Custom)
                    changed |= Row("Custom colour",
                        "Any colour you like. Text on it turns dark or light by itself so it stays readable.",
                        () =>
                        {
                            var rgb = Theme.Rgb(c.CustomAccent);
                            var color = new Vector3(rgb.X, rgb.Y, rgb.Z);
                            if (!ImGui.ColorEdit3("##customAccent", ref color, ImGuiColorEditFlags.DisplayHex)) return false;
                            c.CustomAccent = Theme.ToRgb(color);
                            return true;
                        }, locked: false);
            }
        }

        // Every style side by side. The buttons do nothing: they only show how the real ones look.
        Theme.Section("Preview");
        Theme.PrimaryButton("Main action##preview");
        ImGui.SameLine();
        ImGui.Button("Other action##preview");
        ImGui.SameLine();
        Theme.DangerButton("Stop##preview");
        foreach (var (text, tone) in new[] { ("Idle", Tone.Neutral), ("Running retainers", Tone.Accent), ("On", Tone.Success),
                     ("Needs limits", Tone.Warning), ("Halted", Tone.Danger) })
        {
            Theme.Pill(text, tone);
            ImGui.SameLine();
        }
        ImGui.NewLine();
        if (!c.UseTheme) ImGui.TextDisabled("The theme is off: this is Dalamud's own styling, with STOP kept red.");
    }

    private static bool AccentPicker(Configuration c)
    {
        var names = Theme.Accents.Select(a => a.Name).ToArray();
        var index = Math.Max(0, Array.FindIndex(Theme.Accents, a => a.Choice == c.Accent));
        if (!ImGui.Combo("##accent", ref index, names)) return false;
        c.Accent = Theme.Accents[index].Choice;
        return true;
    }

    private void DrawBuying()
    {
        // Moved here from the Buy List tab (D-051): settings in one window, items and run controls on their tab.
        var b = plugin.Settings.Buying;
        ImGui.TextWrapped("Buys whole stacks from live game listings, never more than the requested quantity. Budgets " +
            "include market tax; travel fees are separate. Every run has a budget: the figure you approve after Shop, or the " +
            "saved one for Buy here. Items and the run buttons are on the Buy List tab.");
        // Sections, so the longest tab reads in parts (D-111).
        Theme.Section("Spending");
        using (var grid = Grid("##buyingSpending"))
        {
            if (grid.Success)
            {
                changed |= Row("Buying enabled",
                    "Master switch for buy runs. Off means no buy run starts: not from Shop, Buy here or /taru buy.",
                    () => Widgets.Bool("##buyingEnabled", b.Enabled, v => b.Enabled = v));
                changed |= Row("Maximum spend per run",
                    "Your saved limit for one buy run, tax included. Shop never proposes or accepts a run budget above " +
                    "it, and Buy here runs on it. 0 means no saved limit: Shop asks you to approve a budget for each " +
                    "run, and Buy here does not run. Per-item caps on the Buy List apply on top of this.",
                    () => Widgets.OptionalGil("##buySpend", b.MaxSpendPerRun, v => b.MaxSpendPerRun = v ?? 0));
                changed |= Row("Budget headroom (%)",
                    "Shop adds this much to the estimated cost of your list when it proposes a run budget, because " +
                    "prices on the live board differ from Universalis data. You see the whole figure and approve it " +
                    "before anything is bought. 0 proposes the estimate alone.",
                    () => Widgets.Int("##budgetHeadroom", b.BudgetHeadroomPercent, v => b.BudgetHeadroomPercent = v,
                        0, ShopApproval.MaxHeadroomPercent));
                changed |= Row("Let the final stack go over budget",
                    "When one more stack would complete an item's order, that stack may go past the run budget (the " +
                    "figure you approved, or the saved one for Buy here), once per run, if the item has a price " +
                    "ceiling or budget of its own (automatic limits always " +
                    "do). The ceiling, the " +
                    "item's budget, NPC prices, your gil and bag space still apply. It is logged and said in chat every " +
                    "time it happens.",
                    () => Widgets.Bool("##finishOver", b.FinishOrderOverBudget, v => b.FinishOrderOverBudget = v));
            }
        }
        Theme.Section("Limits");
        using (var grid = Grid("##buyingLimits"))
        {
            if (grid.Success)
            {
                changed |= Row("Automatic limit margin (%)",
                    "Entries on automatic limits pay at most the median of recent sales on your data centre plus this much per unit, " +
                    "and never more than a reachable NPC charges. Their budget covers the units still wanted at that " +
                    "price, tax included. The run budget above always applies.",
                    () => Widgets.Int("##autoMargin", b.ImportMarginPercent, v => b.ImportMarginPercent = v, 0, 1000));
                changed |= Row("Buy vendor items on the market board",
                    "Off: when an NPC you can reach sells an item for less, runs never pay the board more than the NPC " +
                    "and Scan prices leaves it for you to buy there (the Buy List tooltip names the NPC and zone). " +
                    "On: NPC prices are ignored and the market board decides.",
                    () => Widgets.Bool("##vendorOnMarket", b.VendorItemsOnMarket, v => b.VendorItemsOnMarket = v));
            }
        }
        Theme.Section("Stock");
        using (var grid = Grid("##buyingStock"))
        {
            if (grid.Success)
            {
                changed |= Row("Count saddlebag stock",
                    "Keep-in-stock entries count what your saddlebag held when last seen. It only changes while open, " +
                    "and it is read whenever the game has it loaded.",
                    () => Widgets.Bool("##stockSaddlebag", b.StockCountsSaddlebag, v => b.StockCountsSaddlebag = v));
                changed |= Row("Count retainer stock",
                    "Keep-in-stock entries count what each retainer's inventory held when last opened at the bell. " +
                    "Listings on the market are for sale and never count.",
                    () => Widgets.Bool("##stockRetainers", b.StockCountsRetainers, v => b.StockCountsRetainers = v));
                changed |= Row("Retainer stock valid for (hours)",
                    "Older readings are shown in the Holding tooltip but not counted: ventures or withdrawals made " +
                    "while AutoTataru was not watching would make them wrong. Visit the retainer to refresh.",
                    () => Widgets.Int("##stockAge", b.RetainerStockMaxAgeHours, v => b.RetainerStockMaxAgeHours = v, 1, 720));
            }
        }
        Theme.Section("Travel");
        using (var grid = Grid("##buyingTravel"))
        {
            if (grid.Success)
            {
                changed |= Row("Minimum saving per world",
                    "A planned route only travels to a world when it saves at least this much gil across all entries. " +
                    "Worlds under the line are dropped and their items bought here instead.",
                    () => Widgets.Int("##minSaving", (int)b.MinWorldSavingGil,
                        v => b.MinWorldSavingGil = (uint)Math.Max(0, v), 0, 10_000_000));
                changed |= Row("Only visit ticked worlds",
                    "A route from Shop goes where your data centre is cheapest. Turn this on to limit it to the worlds " +
                    "ticked below; it then says what the other worlds would have saved. Lifestream and vnavmesh must " +
                    "be installed for any route that travels.",
                    () => Widgets.Bool("##crossWorld", b.CrossWorld, v => b.CrossWorld = v));
                // Shown with world visits off too: an approved route that travels also returns home (D-117).
                changed |= Row("Return home when complete",
                    "Travel back to your home world once a route that travelled finishes.",
                    () => Widgets.Bool("##returnHome", b.ReturnHome, v => b.ReturnHome = v));
                changed |= Row("Lifestream command on arrival (optional)",
                    "A fallback only. AutoTataru first uses the game's own teleport to reach a city whose board it " +
                    "has learned. If that cannot help — somewhere you are not attuned, say — this text is sent after " +
                    "/li instead, such as \"limsa\". Leave it empty to rely on the game's teleport alone.",
                    () =>
                    {
                        var command = b.ArrivalCommand;
                        if (!ImGui.InputTextWithHint("##arrivalCommand", "empty = stay where the visit lands", ref command, 64))
                            return false;
                        b.ArrivalCommand = command;
                        return true;
                    });
            }
        }
        if (b.CrossWorld)
        {
            ImGui.Spacing();
            var dataCentre = Worlds.DataCentre;
            ImGui.TextUnformatted($"{(dataCentre.Length > 0 ? dataCentre : "Data centre")} worlds a route may visit " +
                "(none ticked = the whole data centre may be considered)");
            // Each data centre keeps its own ticks (M15); on another one, visits wait until the player is home.
            if (Worlds.Visiting)
                ImGui.TextDisabled("You're visiting another data centre: I only buy on the world you're on until you're home.");
            ImGui.BeginDisabled(plugin.RunActive);
            foreach (var world in Worlds.DataCentreWorlds())
            {
                var selected = b.Worlds.Contains(world.RowId);
                if (ImGui.Checkbox(world.Name.ExtractText(), ref selected))
                {
                    b.Worlds.Remove(world.RowId);
                    if (selected) b.Worlds.Add(world.RowId);
                    changed = true;
                }
                ImGui.SameLine();
            }
            ImGui.NewLine();
            ImGui.EndDisabled();
        }
        ImGui.Spacing();
        ImGui.TextWrapped($"{plugin.Buying.Status} | Reserved spend: {plugin.Buying.Spent:N0} gil");
        if (plugin.Buying.CleanupPending && ImGui.Button("Retry travel stop")) plugin.Buying.Stop();
        Reset("buying", "Resets buying enabled, spend cap, travel options and the selected worlds. Buy List items are kept.", () =>
        {
            var d = new BuyingSettings();
            b.Enabled = d.Enabled;
            b.MaxSpendPerRun = d.MaxSpendPerRun;
            b.BudgetHeadroomPercent = d.BudgetHeadroomPercent;
            b.CrossWorld = d.CrossWorld;
            b.ReturnHome = d.ReturnHome;
            b.VendorItemsOnMarket = d.VendorItemsOnMarket;
            b.FinishOrderOverBudget = d.FinishOrderOverBudget;
            b.StockCountsSaddlebag = d.StockCountsSaddlebag;
            b.StockCountsRetainers = d.StockCountsRetainers;
            b.RetainerStockMaxAgeHours = d.RetainerStockMaxAgeHours;
            b.Worlds.Clear();
        });
    }

    private void DrawHotkeys()
    {
        var s = plugin.Settings.Selling;
        using (var grid = Grid("##hotkeyGrid"))
        {
            if (grid.Success)
            {
                Row("Add hovered item",
                    "Adds the item under the cursor to the Sell List, like /taru add.",
                    () => { hotkeys.Draw("Add hovered item", s.AddHoveredItemHotkey, h => s.AddHoveredItemHotkey = h); return false; });
                Row("Emergency stop",
                    "Halts immediately, wherever you are. The same as STOP and /taru stop.",
                    () => { hotkeys.Draw("Emergency stop", s.EmergencyStopHotkey, h => s.EmergencyStopHotkey = h); return false; });
            }
        }
        ImGui.Spacing();
        ImGui.TextDisabled("Commands always work: /taru add, /taru stop, /taru resume.");
    }

    private void DrawPlugins()
    {
        ImGui.TextWrapped("Plugins that pair well with AutoTataru. Nothing here is needed to sell on your own world. " +
            "Status is read from Dalamud's installed-plugin list; \"Get it\" opens the right Dalamud window, and you install it there.");
        ImGui.Spacing();
        companions.DrawTable();
        ImGui.Spacing();
        companions.DrawMissing();
    }

    /// <summary>Two-column settings grid: label plus help marker, then a control sized to a shared column.</summary>
    private static ImRaii.TableDisposable Grid(string id)
    {
        var table = ImRaii.Table(id, 2, ImGuiTableFlags.SizingFixedFit);
        if (!table.Success) return table;
        ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthFixed, 190 * ImGuiHelpers.GlobalScale);
        return table;
    }

    private bool Row(string label, string help, Func<bool> control, bool locked = true)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGuiComponents.HelpMarker(help);
        ImGui.TableNextColumn();
        var disabled = locked && plugin.RunActive;
        ImGui.BeginDisabled(disabled);
        ImGui.SetNextItemWidth(-1);
        var result = control();
        ImGui.EndDisabled();
        if (disabled && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(LockedTip);
        return result;
    }

    private void Reset(string id, string tip, Action reset)
    {
        ImGui.Spacing();
        ImGui.BeginDisabled(plugin.RunActive);
        if (ImGui.SmallButton($"Reset to defaults##{id}"))
        {
            reset();
            changed = true;
            plugin.Decisions.Record("Settings", "Reset to defaults", tip);
        }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(plugin.RunActive ? LockedTip : tip);
    }

    private static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }
}
