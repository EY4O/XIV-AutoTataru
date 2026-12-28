using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using MarketPilot.Core.Config;
using MarketPilot.Core.Game;
using MarketPilot.Core.Logging;
using MarketPilot.Core.Tasks;
using MarketPilot.Game;
using MarketPilot.UI;
using MarketPilot.Tasks;

namespace MarketPilot;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IKeyState KeyState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IContextMenu ContextMenu { get; private set; } = null!;
    [PluginService] internal static IGameInventory GameInventory { get; private set; } = null!;
    [PluginService] internal static IMarketBoard MarketBoard { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static ITextureReadbackProvider TextureReadback { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider Interop { get; private set; } = null!;

    private const string CommandName = "/taru";
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromSeconds(1);

    public readonly WindowSystem WindowSystem = new("MarketPilot");

    private DateTime? dirtySince;

    /// <summary>Set when the settings file could not be read, until the player has been told in chat (D-130).</summary>
    private string? unreadableNotice;

    /// <summary>
    /// The saved settings, or null for a fresh install. Dalamud 15.0.4 throws for a settings file that is not valid JSON,
    /// and returns null for an empty one or the word "null" (read from its code, D-130). Either way the file is copied
    /// beside itself before anything can save over it. If the copy cannot be made, the plugin does not load.
    /// </summary>
    private Configuration? LoadConfiguration()
    {
        Exception? failure = null;
        try
        {
            if (PluginInterface.GetPluginConfig() is Configuration saved) return saved;
        }
        catch (Exception ex) { failure = ex.InnerException ?? ex; }
        if (UnreadableConfig.SetAside(PluginInterface.ConfigFile.FullName, DateTimeOffset.Now) is not { } copy) return null;
        Log.Error(failure, $"The settings file could not be read. It was copied to {copy} and AutoTataru started with new settings.");
        unreadableNotice = "Your settings could not be read, so AutoTataru started with new ones and empty lists. The old file " +
            $"was kept as {System.IO.Path.GetFileName(copy)} in Dalamud's pluginConfigs folder.";
        return null;
    }

    public Plugin()
    {
        var saved = LoadConfiguration();
        Configuration = saved ?? new Configuration();
        // A fresh install is greeted by the welcome guide once (D-102); existing players find it in the About tab.
        if (saved == null && unreadableNotice == null)
        {
            Configuration.Onboarding.FreshInstall = true;
            Configuration.Onboarding.AutoOpenPending = true;
            dirtySince = DateTime.UtcNow;
        }
        Theme.Use(Configuration); // the look the windows wear, and its switch (D-111)
        // D-046: the character-postprocess mode was merged into the per-retainer mode and has no UI; never leave it on.
        Configuration.Settings.Selling.AfterAutoRetainer = false;
        if (Configuration.Version < Configuration.CurrentVersion)
        {
            // Version 1 had no Buy List groups; its entries load with no group, which buys exactly as before.
            // Version 2 had no automatic limits; entries load as Manual, and imports still without limits become Auto.
            if (Configuration.Version < 3) Configuration.Settings.Buying.MigrateToLimitModes();
            // Version 3 had no automatic minimum price (D-122). It is on for every install, so entries left with no
            // minimum now sell: count them, to tell the player once in chat.
            if (Configuration.Version < 4)
                Configuration.AutomaticMinimumNotice = Configuration.Settings.GlobalSellList
                    .Concat(Configuration.Settings.Characters.Values.SelectMany(c => c.SellList))
                    .Count(i => i.Enabled && i.MinPrice == null);
            Configuration.Version = Configuration.CurrentVersion;
            Configuration.Save();
        }
        Decisions = new DecisionLog();
        Halt = new HaltSwitch();
        Pacing = new ActionPacer(Halt, () => Settings.ActionIntervalMilliseconds);
        Pacing.Allowed += action => Decisions.Record("Pacing", "Allowed", action);
        Items = new ItemCatalog(DataManager);
        Vendors = new VendorCatalog(this);
        CurrencyShops = new CurrencyShopCatalog(this);
#if DEBUG
        ShopProbe = new ShopProbe(this);
#endif
        Input = new InputWatcher(Framework, GameGui, KeyState, () => Settings.Selling);
        PricingCommand = new PriceCommand(this);
        Floors = new FloorPrefill(this, PricingCommand);
        Observations = new ReadOnlyGame(this, PricingCommand);
        Selling = new SellRun(this, PricingCommand);
        RetainerRuns = new MultiRetainerRun(this);
        Buying = new BuyRun(this);
        CurrencyRuns = new CurrencyRun(this);
        Shopping = new ShoppingScanner(this);
        ImportLimits = new ImportLimitFiller(this);
        AutoLimitBook = new AutoLimitBook();
        AutoFloors = new AutoFloorBook();
        AutoRetainer = new AutoRetainerIntegration(this);
        AutoRetainerRetainers = new AutoRetainerRetainerHandoff(this);

        MainWindow = new MainWindow(this);
        ConfigWindow = new ConfigWindow(this);
        TeamcraftImport = new TeamcraftImportWindow(this);
        Welcome = new WelcomeWindow(this);
        GettingStarted = new GettingStarted(this);
        WindowSystem.AddWindow(MainWindow);
        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(TeamcraftImport);
        WindowSystem.AddWindow(Welcome);
        InventoryMenu = new InventoryContextMenu(ContextMenu, this, PricingCommand);
        Toolbar = new RetainerToolbar(this);
        Discovery = new ListingDiscovery(this);

        Decisions.Added += e => Log.Information($"[Decision] {e.Action}: {e.Decision} — {e.Reason}" +
                                                (e.Item != null ? $" (item: {e.Item})" : "") +
                                                (e.Retainer != null ? $" (retainer: {e.Retainer})" : ""));
        Halt.Halted += reason => ChatGui.PrintError($"HALTED: {reason}. Use '{CommandName} resume' to clear.", "AutoTataru", null);
        Input.AddHoveredPressed += item => AddItem(item, "Hotkey over hovered item");
        Input.StopPressed += () => EmergencyStop("Emergency stop hotkey");

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open AutoTataru. Subcommands: config | welcome | add | price <itemId> [hq] | sell | sellall | shop | buy | stop | resume | help"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.Draw += Toolbar.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;
        ClientState.Logout += OnLogout;

        Decisions.Record("Startup", "Loaded", $"{PluginInterface.Manifest.Name} {PluginInterface.Manifest.AssemblyVersion} started.");
    }

    public Configuration Configuration { get; }
    public MarketPilotSettings Settings => Configuration.Settings;
    public DecisionLog Decisions { get; }
    public HaltSwitch Halt { get; }
    public ActionPacer Pacing { get; }
    public ItemCatalog Items { get; }
    public VendorCatalog Vendors { get; }
    public CurrencyShopCatalog CurrencyShops { get; }
#if DEBUG
    public ShopProbe ShopProbe { get; }
#endif
    public InputWatcher Input { get; }
    public ReadOnlyGame Observations { get; }
    public FloorPrefill Floors { get; }
    public SellRun Selling { get; }
    public MultiRetainerRun RetainerRuns { get; }
    public BuyRun Buying { get; }
    public CurrencyRun CurrencyRuns { get; }
    public AutoRetainerIntegration AutoRetainer { get; }
    public AutoRetainerRetainerHandoff AutoRetainerRetainers { get; }
    public ShoppingScanner Shopping { get; }
    public ImportLimitFiller ImportLimits { get; }
    public AutoLimitBook AutoLimitBook { get; }
    public AutoFloorBook AutoFloors { get; }
    public TeamcraftImportWindow TeamcraftImport { get; }
    private WelcomeWindow Welcome { get; }
    public GettingStarted GettingStarted { get; }

    /// <param name="page">A page to open at, such as "glossary"; otherwise wherever the guide was left.</param>
    public void OpenWelcome(string? page = null) => Welcome.Open(page);

    public void ShowMainWindow() => MainWindow.IsOpen = true;
    public PriceCommand PricingCommand { get; }
    private InventoryContextMenu InventoryMenu { get; }
    private MainWindow MainWindow { get; }
    private ConfigWindow ConfigWindow { get; }
    private RetainerToolbar Toolbar { get; }
    public ListingDiscovery Discovery { get; }

    /// <summary>A run, loop wait or AutoRetainer handoff is active; Sell List changes would trip its settings guard.</summary>
    public bool RunActive => Selling.Running || RetainerRuns.Running || Buying.Running || CurrencyRuns.Running || AutoRetainer.Pending || AutoRetainerRetainers.Pending;

    /// <summary>Current character (content ID, name), or null when not logged in.</summary>
    public (ulong ContentId, string Name)? CurrentCharacter =>
        PlayerState.IsLoaded && PlayerState.ContentId != 0 ? (PlayerState.ContentId, PlayerState.CharacterName) : null;

    /// <summary>Request a save; writes are debounced so typing in fields doesn't hammer the disk.</summary>
    public void MarkDirty()
    {
        dirtySince = DateTime.UtcNow;
        SettingsRevision++;
    }

    /// <summary>Moves with every change to the configuration, so a run compares its settings only when it must (D-130).</summary>
    public long SettingsRevision { get; private set; }

    /// <summary>The list items are added to: the character list if chosen and logged in, else the global list.</summary>
    public List<SellItem> ListFor(bool characterList)
    {
        if (characterList && CurrentCharacter is { } c)
            return Settings.GetOrCreateCharacter(c.ContentId, c.Name).SellList;
        return Settings.GlobalSellList;
    }

    public SellItem? AddItem(HoveredItemId hovered, string source) =>
        AddItem(hovered.ItemId, hovered.IsHq, Configuration.HoverAddsToCharacterList, source);

    public SellItem? AddItem(uint itemId, bool hq, bool toCharacterList, string source)
    {
        var info = Items.Get(itemId);
        if (info == null)
        {
            Decisions.Record("AddItem", "Rejected", $"Unknown item ID {itemId}. Source: {source}.");
            return null;
        }
        if (!info.IsMarketable)
        {
            Decisions.Record("AddItem", "Rejected", $"Item cannot be sold on the market board. Source: {source}.", info.Name);
            ChatGui.PrintError($"{info.Name} can't be sold on the market board.", "AutoTataru", null);
            return null;
        }

        var useCharacter = toCharacterList && CurrentCharacter != null;
        var list = ListFor(useCharacter);
        var entry = MarketPilotSettings.AddOrGetExisting(
            list, SellItem.CreateDefault(info.Id, info.Name, hq && info.CanBeHq, info.StackSize), out var added);
        var scope = useCharacter ? "character list" : "global list";
        var quality = entry.Quality == ItemQuality.HqOnly ? "HQ" : "NQ";

        if (added)
        {
            // With the automatic minimum on (D-122) nothing is prefilled: each run works the floor out.
            var automatic = Settings.Selling.AutomaticMinPrice;
            Decisions.Record("AddItem", $"Added to {scope}", $"{source}. Defaults: {quality}, stack {entry.StackSize}, " +
                (automatic ? "automatic minimum price." : "no min price (won't list until set)."), info.Name);
            ChatGui.Print($"Added {info.Name} ({quality}) to the {scope}. " + (automatic
                ? "Its minimum price is automatic; type one on the Sell List to fix it yourself."
                : "Checking sale history to prefill its minimum price."), "AutoTataru", null);
            MarkDirty();
        }
        else
        {
            Decisions.Record("AddItem", "Already listed", $"{source}. {quality} entry already exists in the {scope}.", info.Name);
        }

        MainWindow.ShowSellListAndSelect(entry.Id, useCharacter);
        Floors.Enqueue(entry, hq);
        return entry;
    }

    /// <summary>
    /// Adds an item found listed on a retainer, disabled, and tells the player in a system message (D-045). Only called
    /// while no run is active. The minimum is prefilled from sale history; nothing is listed or repriced until enabled.
    /// </summary>
    public void AddDiscovered(uint itemId, bool hq, string retainer)
    {
        var info = Items.Get(itemId);
        if (info == null || !info.IsMarketable) return;
        var useCharacter = Configuration.HoverAddsToCharacterList && CurrentCharacter != null;
        var entry = SellItem.CreateDefault(info.Id, info.Name, hq && info.CanBeHq, info.StackSize);
        entry.Enabled = false;
        var list = ListFor(useCharacter);
        entry = MarketPilotSettings.AddOrGetExisting(list, entry, out var added);
        if (!added) return;
        MarkDirty();
        var quality = entry.Quality == ItemQuality.HqOnly ? "HQ" : "NQ";
        var scope = useCharacter ? "character list" : "global list";
        var review = Settings.Selling.AutomaticMinPrice ? "enable it" : "review its minimum price and enable it";
        Decisions.Record("AddItem", $"Added disabled to {scope}",
            $"Found listed on {retainer} but not on the Sell List. To let AutoTataru manage it, {review}.",
            info.Name, retainer);
        ChatGui.Print(new Dalamud.Game.Text.XivChatEntry
        {
            Type = Dalamud.Game.Text.XivChatType.SystemMessage,
            Message = new Dalamud.Game.Text.SeStringHandling.SeStringBuilder()
                .AddText("[AutoTataru] Found ").AddItemLink(info.Id, hq)
                .AddText($" ({quality}) listed on {retainer} but not on your Sell List. Added it to the {scope}, disabled: " +
                    $"{review} to let AutoTataru manage it.").Build(),
        });
        Floors.Enqueue(entry, hq);
    }

    public void EmergencyStop(string reason)
    {
        if (Halt.Halt(reason))
            Decisions.Record("Halt", "Stopped", reason);
#if DEBUG
        ShopProbe.Stop("Emergency stop");
#endif
    }

    public void Resume()
    {
        if (!Halt.IsHalted) return;
        Decisions.Record("Halt", "Resumed", $"User cleared halt (was: {Halt.Reason}).");
        Halt.Reset();
        ChatGui.Print("Halt cleared.", "AutoTataru", null);
    }

    public void Dispose() => Shutdown.Run((name, ex) => Log.Error(ex, $"Unloading: {name} failed; the rest continued."),
#if DEBUG
        ("shop recorder", ShopProbe.Dispose),
#endif
        // First, so that no frame can start a new step while the runs are being ended.
        ("frame updates", () => Framework.Update -= OnFrameworkUpdate),
        ("logout event", () => ClientState.Logout -= OnLogout),
        ("item menu", InventoryMenu.Dispose),
        ("AutoRetainer handoff", AutoRetainer.Dispose),
        ("AutoRetainer retainer handoff", AutoRetainerRetainers.Dispose),
        ("buy run", Buying.Stop),
        ("currency run", CurrencyRuns.Stop),
        ("retainer run", RetainerRuns.Stop),
        ("sell run", Selling.Dispose),
        ("buying", Buying.Dispose),
        ("price scan", Shopping.Dispose),
        ("limit filler", ImportLimits.Dispose),
        ("checklist", GettingStarted.Dispose),
        ("minimum price filler", Floors.Dispose),
        ("observations", Observations.Dispose),
        ("price command", PricingCommand.Dispose),
        ("windows", () => PluginInterface.UiBuilder.Draw -= WindowSystem.Draw),
        ("retainer toolbar", () => PluginInterface.UiBuilder.Draw -= Toolbar.Draw),
        ("pictures", SharpImages.Clear),
        ("settings button", () => PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi),
        ("main button", () => PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi),
        ("command", () => CommandManager.RemoveHandler(CommandName)),
        ("input", Input.Dispose),
        ("window list", WindowSystem.RemoveAllWindows),
        ("settings", () => { if (dirtySince != null) Configuration.Save(); }));

    // The event only sets this; the runs are stopped on the next frame, where everything else about them happens.
    private volatile bool loggedOut;
    private void OnLogout(int type, int code) => loggedOut = true;

    /// <summary>Ends whatever was running when the character logged out, so logging back in cannot resume it (D-130).</summary>
    private void HandleLogout()
    {
        if (!loggedOut) return;
        loggedOut = false;
        if (LogoutRule.Halts(RunActive, Buying.ChangingWorld)) EmergencyStop("The character logged out during a run");
        else if (Buying.ChangingWorld) Decisions.Record("Travel", "Note", "The game reported a logout during this run's own world visit; the run continues.");
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        HandleLogout();
        PricingCommand.Update();
        Floors.Update();
        Observations.Update();
        // Validate the handoff before any native selling step can run this frame.
        AutoRetainer.Update();
        AutoRetainerRetainers.Update();
        Selling.Update();
        RetainerRuns.Update();
        Buying.Update();
        CurrencyRuns.Update();
        Vendors.Observe();
#if DEBUG
        ShopProbe.Update();
#endif
        ImportLimits.Update();
        GettingStarted.Update();
        Discovery.Update();
        TellAutomaticMinimum();
        if (dirtySince is { } since && DateTime.UtcNow - since >= SaveDebounce)
        {
            dirtySince = null;
            Configuration.Save();
        }
    }

    /// <summary>
    /// Once, after the update that brought the automatic minimum price (D-122): say how many entries it now prices,
    /// and where to turn it off. Waits for a character, so the line lands in a chat log the player sees.
    /// </summary>
    private void TellAutomaticMinimum()
    {
        if (unreadableNotice != null && CurrentCharacter != null)
        {
            ChatGui.PrintError(unreadableNotice, "AutoTataru", null);
            Decisions.Record("Settings", "Unreadable", unreadableNotice);
            unreadableNotice = null;
        }
        var count = Configuration.AutomaticMinimumNotice;
        if (count <= 0 || CurrentCharacter == null) return;
        Configuration.AutomaticMinimumNotice = 0;
        MarkDirty();
        var text = $"{count:N0} Sell List entr{(count == 1 ? "y" : "ies")} with no minimum price now " +
            $"use{(count == 1 ? "s" : "")} an automatic minimum, worked out from recent sales in each run. " +
            "Settings > Pricing > Automatic minimum price turns this off.";
        Decisions.Record("Settings", "Automatic minimum price", text);
        ChatGui.Print(text, "AutoTataru", null);
    }

    private void OnCommand(string command, string args)
    {
        var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 0 && parts[0].Equals("price", StringComparison.OrdinalIgnoreCase))
        {
            PricingCommand.Start(parts);
            return;
        }
#if DEBUG
        // Only in development builds, for the M20a checklist (D-125): what an item costs in currency shops, and the raw counters behind
        // the held amounts. Reads only.
        if (parts.Length > 0 && parts[0].Equals("shopcost", StringComparison.OrdinalIgnoreCase))
        {
            var wanted = args.Trim()[parts[0].Length..].Trim();
            var found = uint.TryParse(wanted, out var typedId) ? Items.Get(typedId) : Items.FindExact(wanted);
            if (found == null) { ChatGui.PrintError("Usage: /taru shopcost <item id or exact item name>", "AutoTataru", null); return; }
            foreach (var line in CurrencyShops.Describe(found.Id))
            {
                Decisions.Record("Currency shop", "Check", line, found.Name);
                ChatGui.Print(line, "AutoTataru", null);
            }
            return;
        }
        // Only in development builds, for M20b (D-126): a record-only recorder for an NPC's currency shop. It sends
        // nothing. The same command stops it.
        if (parts.Length > 0 && parts[0].Equals("probeshop", StringComparison.OrdinalIgnoreCase))
        {
            ShopProbe.Start(args.Trim()[parts[0].Length..]);
            return;
        }
#endif
        switch (args.Trim().ToLowerInvariant())
        {
            case "buy":
                Buying.Start();
                break;
            case "shop":
                // Scan and show the route for approval (M18e, D-123). Read-only: nothing moves until the approval.
                Shopping.Start();
                MainWindow.ShowBuyList();
                break;
            case "sell":
                if (!RetainerRuns.Running) Selling.Start();
                break;
            case "sellall":
                RetainerRuns.Start();
                break;
            case "":
                ToggleMainUi();
                break;
            case "config":
                ToggleConfigUi();
                break;
            case "add":
                if (Input.CurrentOrRecentHover() is { } item)
                    AddItem(item, "/taru add");
                else
                    ChatGui.PrintError("No item hovered in the last 30 seconds. Hover an item first.", "AutoTataru", null);
                break;
            case "stop":
                EmergencyStop("/taru stop");
                break;
            case "welcome":
                OpenWelcome();
                break;
            case "resume":
                Resume();
                break;
            default:
                ChatGui.Print($"{CommandName} — main window | config | welcome (the guide) | add (last hovered item) | price <itemId> [hq] | sell | sellall | shop (scan prices, then you approve) | buy (here, on the saved budget) | stop (emergency halt) | resume", "AutoTataru", null);
                break;
        }
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
