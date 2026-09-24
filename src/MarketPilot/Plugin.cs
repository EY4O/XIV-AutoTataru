using System;
using System.Collections.Generic;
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
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;

    private const string CommandName = "/taru";
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromSeconds(1);

    public readonly WindowSystem WindowSystem = new("MarketPilot");

    private DateTime? dirtySince;

    public Plugin()
    {
        var saved = PluginInterface.GetPluginConfig() as Configuration;
        Configuration = saved ?? new Configuration();
        // A fresh install is greeted by the welcome guide once (D-102); existing players find it in the About tab.
        if (saved == null)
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
            Configuration.Version = Configuration.CurrentVersion;
            Configuration.Save();
        }
        Decisions = new DecisionLog();
        Halt = new HaltSwitch();
        Pacing = new ActionPacer(Halt, () => Settings.ActionIntervalMilliseconds);
        Pacing.Allowed += action => Decisions.Record("Pacing", "Allowed", action);
        Items = new ItemCatalog(DataManager);
        Vendors = new VendorCatalog(this);
        Input = new InputWatcher(Framework, GameGui, KeyState, () => Settings.Selling);
        PricingCommand = new PriceCommand(this);
        Floors = new FloorPrefill(this, PricingCommand);
        Observations = new ReadOnlyGame(this, PricingCommand);
        Selling = new SellRun(this, PricingCommand);
        RetainerRuns = new MultiRetainerRun(this);
        Buying = new BuyRun(this);
        Shopping = new ShoppingScanner(this);
        ImportLimits = new ImportLimitFiller(this);
        AutoLimitBook = new AutoLimitBook();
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
            HelpMessage = "Open AutoTataru. Subcommands: config | welcome | add | price <itemId> [hq] | sell | sellall | buy | stop | resume | help"
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.Draw += Toolbar.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
        Framework.Update += OnFrameworkUpdate;

        Decisions.Record("Startup", "Loaded", $"{PluginInterface.Manifest.Name} {PluginInterface.Manifest.AssemblyVersion} started.");
    }

    public Configuration Configuration { get; }
    public MarketPilotSettings Settings => Configuration.Settings;
    public DecisionLog Decisions { get; }
    public HaltSwitch Halt { get; }
    public ActionPacer Pacing { get; }
    public ItemCatalog Items { get; }
    public VendorCatalog Vendors { get; }
    public InputWatcher Input { get; }
    public ReadOnlyGame Observations { get; }
    public FloorPrefill Floors { get; }
    public SellRun Selling { get; }
    public MultiRetainerRun RetainerRuns { get; }
    public BuyRun Buying { get; }
    public AutoRetainerIntegration AutoRetainer { get; }
    public AutoRetainerRetainerHandoff AutoRetainerRetainers { get; }
    public ShoppingScanner Shopping { get; }
    public ImportLimitFiller ImportLimits { get; }
    public AutoLimitBook AutoLimitBook { get; }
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
    public bool RunActive => Selling.Running || RetainerRuns.Running || Buying.Running || AutoRetainer.Pending || AutoRetainerRetainers.Pending;

    /// <summary>Current character (content ID, name), or null when not logged in.</summary>
    public (ulong ContentId, string Name)? CurrentCharacter =>
        PlayerState.IsLoaded && PlayerState.ContentId != 0 ? (PlayerState.ContentId, PlayerState.CharacterName) : null;

    /// <summary>Request a save; writes are debounced so typing in fields doesn't hammer the disk.</summary>
    public void MarkDirty() => dirtySince = DateTime.UtcNow;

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
            Decisions.Record("AddItem", $"Added to {scope}",
                $"{source}. Defaults: {quality}, stack {entry.StackSize}, no min price (won't list until set).", info.Name);
            ChatGui.Print($"Added {info.Name} ({quality}) to the {scope}. Checking sale history to prefill its minimum price.", "AutoTataru", null);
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
        Decisions.Record("AddItem", $"Added disabled to {scope}",
            $"Found listed on {retainer} but not on the Sell List. Review its minimum and enable it to let AutoTataru manage it.",
            info.Name, retainer);
        ChatGui.Print(new Dalamud.Game.Text.XivChatEntry
        {
            Type = Dalamud.Game.Text.XivChatType.SystemMessage,
            Message = new Dalamud.Game.Text.SeStringHandling.SeStringBuilder()
                .AddText("[AutoTataru] Found ").AddItemLink(info.Id, hq)
                .AddText($" ({quality}) listed on {retainer} but not on your Sell List. Added it to the {scope}, disabled: " +
                    "review its minimum price and enable it to let AutoTataru manage it.").Build(),
        });
        Floors.Enqueue(entry, hq);
    }

    public void EmergencyStop(string reason)
    {
        if (Halt.Halt(reason))
            Decisions.Record("Halt", "Stopped", reason);
    }

    public void Resume()
    {
        if (!Halt.IsHalted) return;
        Decisions.Record("Halt", "Resumed", $"User cleared halt (was: {Halt.Reason}).");
        Halt.Reset();
        ChatGui.Print("Halt cleared.", "AutoTataru", null);
    }

    public void Dispose()
    {
        InventoryMenu.Dispose();
        AutoRetainer.Dispose();
        AutoRetainerRetainers.Dispose();
        Buying.Stop();
        RetainerRuns.Stop();
        Selling.Dispose();
        Buying.Dispose();
        Shopping.Dispose();
        ImportLimits.Dispose();
        GettingStarted.Dispose();
        Floors.Dispose();
        Observations.Dispose();
        PricingCommand.Dispose();
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.Draw -= Toolbar.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);

        Input.Dispose();
        WindowSystem.RemoveAllWindows();

        if (dirtySince != null) Configuration.Save();
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        PricingCommand.Update();
        Floors.Update();
        Observations.Update();
        // Validate the handoff before any native selling step can run this frame.
        AutoRetainer.Update();
        AutoRetainerRetainers.Update();
        Selling.Update();
        RetainerRuns.Update();
        Buying.Update();
        Vendors.Observe();
        ImportLimits.Update();
        GettingStarted.Update();
        Discovery.Update();
        if (dirtySince is { } since && DateTime.UtcNow - since >= SaveDebounce)
        {
            dirtySince = null;
            Configuration.Save();
        }
    }

    private void OnCommand(string command, string args)
    {
        var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 0 && parts[0].Equals("price", StringComparison.OrdinalIgnoreCase))
        {
            PricingCommand.Start(parts);
            return;
        }
        switch (args.Trim().ToLowerInvariant())
        {
            case "buy":
                Buying.Start();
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
                ChatGui.Print($"{CommandName} — main window | config | welcome (the guide) | add (last hovered item) | price <itemId> [hq] | sell | sellall | buy | stop (emergency halt) | resume", "AutoTataru", null);
                break;
        }
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
