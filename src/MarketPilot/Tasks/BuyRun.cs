using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game;
using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;
using MarketPilot.Core.Vendors;
using MarketPilot.Game;

namespace MarketPilot.Tasks;

public sealed class BuyRun
{
    private readonly Plugin plugin;
    private readonly BuyingGame game;
    private readonly Travel travel;
    private readonly TaskRunner runner;
    private BuyingPlan? ledger;
    private ulong character;
    private string dataCentre = ""; // where automatic limits are priced: the data centre the run started on (M15)
    private readonly SettingsGuard settingsGuard;
    private bool wasRunning;
    public bool Running => runner.Running;
    public string Status => travel.CleanupError ?? runner.Status;
    public bool CleanupPending => travel.CleanupError != null;
    public ulong Spent => ledger?.Spent ?? 0;

    /// <summary>The budget of the current or last run: the approved figure, or the saved budget for Buy here (D-123).</summary>
    public uint Budget { get; private set; }

    /// <summary>What the current or last run has verifiably bought (D-130).</summary>
    public RunReceipt Receipt { get; } = new();

    /// <summary>The last run ended before its list was done, so a new run would start over.</summary>
    public bool EndedEarly { get; private set; }

    /// <summary>A world visit that this run started is under way: the character may log out and in as part of it.</summary>
    public bool ChangingWorld => Running && travel.IsTravelling;

    public BuyRun(Plugin plugin)
    {
        this.plugin = plugin; runner = new(plugin.Halt); game = new(plugin); travel = new(plugin);
        settingsGuard = new(Config, () => plugin.SettingsRevision);
        runner.Changed += status => plugin.Decisions.Record("Buy run", status, $"Reserved purchase spend: {Spent:N0} gil, including tax.");
    }
    private string Config() => JsonSerializer.Serialize(new { plugin.Settings.Buying, plugin.Settings.ActionIntervalMilliseconds });

    /// <summary>Buying reads the game's English purchase dialog, so it runs on the English client only for now (M16).</summary>
    public static bool EnglishClient => Plugin.ClientState.ClientLanguage == ClientLanguage.English;
    public const string NotEnglish = "Buying needs the English game client for now.";
    /// <param name="spending">The step is about to spend: compare the settings in full, not only when they moved.</param>
    private void Guard(uint? world = null, bool spending = false)
    {
        if (plugin.AutoRetainer.BlocksManualRuns) throw new InvalidOperationException("AutoRetainer integration enabled during buying.");
        var current = plugin.CurrentCharacter?.ContentId;
        var loadingDuringTravel = current == null && world == null && travel.IsTravelling;
        if ((!loadingDuringTravel && current != character) || settingsGuard.Changed(spending) || !plugin.Settings.Buying.Enabled ||
            world != null && Travel.CurrentWorld != world)
            throw new InvalidOperationException("Character, world or buying settings changed. Restart explicitly.");
    }

    /// <summary>
    /// "Buy here": this world only, on the saved run budget, straight from the live board (D-112, D-123). It opens the
    /// board itself, walking or teleporting to one when needed (D-124).
    /// </summary>
    public void Start() => Start(null);

    /// <param name="plan">
    /// A route from the price scan that the player approved (D-075), or null to buy on this world only. The run that
    /// visited every ticked world in order is gone (M18e, D-123).
    /// </param>
    /// <param name="approved">
    /// The run budget the player approved with <paramref name="plan"/>, for this run only (D-123). A run without a
    /// route has none and uses the saved budget, which must then be above 0.
    /// </param>
    public void Start(ShoppingRoute? plan, uint? approved = null)
    {
        if (Running || plugin.Selling.Running || plugin.RetainerRuns.Running || plugin.CurrencyRuns.Running || plugin.Halt.IsHalted) return;
        try
        {
            // The purchase confirmation is checked against English text (A-003); other clients come later (M19).
            if (!EnglishClient) throw new InvalidOperationException(NotEnglish);
            if (plugin.AutoRetainer.BlocksManualRuns) throw new InvalidOperationException("Disable AutoRetainer integration before buying.");
            if (CleanupPending) throw new InvalidOperationException("Retry travel cleanup before starting another run.");
            var settings = plugin.Settings.Buying;
            if (plugin.CurrentCharacter == null || !settings.Enabled)
                throw new InvalidOperationException("Log in and enable Buying first.");
            // Every run has a budget before it touches the board: the figure approved with a route, checked again here
            // against the saved limit, or the saved budget itself. Without a route, 0 still refuses (D-123).
            uint budget;
            if (plan != null)
            {
                if (approved is not { } figure) throw new InvalidOperationException("Approve a run budget for the route first.");
                if (ShopApproval.Check(figure, settings.MaxSpendPerRun) is { } refused) throw new InvalidOperationException(refused);
                // One approval is for one run (D-130), whoever asks: a used or old route is refused here too.
                if (plugin.Shopping.Offer.Refusal is { } spent) throw new InvalidOperationException(spent);
                budget = figure;
            }
            else if (settings.MaxSpendPerRun == 0)
                throw new InvalidOperationException("Buy here needs a saved run budget above 0 (Settings > Buying > " +
                    "Maximum spend per run). Or press Shop on the Buy List: it proposes a budget for you to approve.");
            else budget = settings.MaxSpendPerRun;
            var merged = BuyEntries.Merge(settings);
            if (merged.FirstOrDefault(m => m.Conflict != null) is { } conflict)
                throw new InvalidOperationException($"{conflict.Item.Name}: {conflict.Conflict}");
            var items = merged.Select(m => m.Item).ToArray();
            // Currency-shop entries are not market purchases and are left out above (M20a, D-125).
            if (items.Length == 0)
                throw new InvalidOperationException("No market-board entry on the Buy List is switched on.");
            foreach (var item in items)
            {
                var info = plugin.Items.Get(item.ItemId);
                var problem = item.SkipReason() ?? (info is not { IsMarketable: true } ? "It can't be bought on the market board."
                    : item.Hq && !info.CanBeHq ? "It has no HQ version." : null);
                if (problem != null) throw new InvalidOperationException($"{item.Name}: {problem}");
            }
            var worlds = Worlds.DataCentreWorlds();
            var current = Travel.CurrentWorld;
            if (worlds.All(w => w.RowId != current)) throw new InvalidOperationException("Buying works on public worlds only.");
            // On another data centre, only this world is bought on until the player is home (user decision, M15).
            var visiting = Worlds.Visiting;
            dataCentre = Worlds.DataCentre;
            var route = new List<uint> { current };
            // The scan's entries are copies from when it ran; buy with today's entries, and refuse if one has gone.
            var byKey = items.ToDictionary(i => (i.ItemId, i.Hq));
            var stops = plan?.Stops.ToDictionary(s => (uint)s.WorldId, s => s.Items.Select(i =>
                byKey.GetValueOrDefault((i.Item.ItemId, i.Item.Hq)) ?? throw new InvalidOperationException(
                    $"{i.Item.Name} is no longer active on the Buy List. Press Shop again.")).ToArray());
            if (plan != null)
            {
                if (plan.Stops.Count == 0) throw new InvalidOperationException("The approved route has no stops.");
                if (plan.Travels && visiting)
                    throw new InvalidOperationException("You're visiting another data centre, so I only buy on this world " +
                        "until you're home. Use Buy here to shop on this world.");
                if (plan.Travels)
                {
                    travel.CheckAvailable();
                    // Lifestream picks the arrival city, so the board that matters is the one there (D-080). Until a
                    // visit has taught us where that is, the current zone is the best guess.
                    var arrival = plugin.Configuration.ArrivalTerritory is var known and not 0
                        ? known : Plugin.ClientState.TerritoryType;
                    // A board known anywhere is enough: the run can teleport to that city with the game's own
                    // teleport, and only needs the zone itself when nothing at all has been learned (D-082).
                    if (plugin.Configuration.BoardSpots.Count == 0)
                        throw new InvalidOperationException("No market board has been located yet, so an arrival would " +
                            "have nowhere to go. Open any city's market board once first; I remember where it stands.");
                    if (!plugin.Configuration.BoardSpots.ContainsKey(arrival))
                        plugin.Decisions.Record("Buy", "Arrival needs a teleport",
                            $"No board known in territory {arrival}, where world visits land; each stop will teleport " +
                            "to a city whose board is known, at the usual fee.");
                }
                if (plan.Stops.Any(s => worlds.All(w => w.RowId != (uint)s.WorldId)))
                    throw new InvalidOperationException("The route names a world outside the data centre you are on. Press Shop again.");
                route = [current, .. plan.Stops.Select(s => (uint)s.WorldId).Where(id => id != current).Distinct()];
                if (!stops!.ContainsKey(current) && !game.Ready) route.RemoveAt(0); // nothing to buy here: leave straight away
            }
            character = plugin.CurrentCharacter.Value.ContentId; settingsGuard.Begin();
            ledger = new(budget) { AllowFinalStackOverrun = settings.FinishOrderOverBudget };
            Budget = budget;
            overrunNoted = false;
            game.ResetClose(); game.ResetSearch(); skipNoted.Clear(); unverified = null; active = items;
            Receipt.Clear(); EndedEarly = false;
            // Saddlebag and retainer stock are last readings: fix them now and never re-read mid-run (D-089).
            baseline = items.Where(i => i.KeepInStock).ToDictionary(i => (i.ItemId, i.Hq),
                i => plugin.Observations.StoredStockOf(i.ItemId, i.Hq, settings.StockOptions));
            foreach (var (key, stored) in baseline.Where(p => p.Value > 0))
                plugin.Decisions.Record("Buy", "Stock elsewhere", $"{stored:N0} held in the saddlebag or retainers counts " +
                    "towards the stock level for this run.", items.First(i => (i.ItemId, i.Hq) == key).Name);
            // Never pay the board more than an NPC (D-093), unless the user opted in to buying vendor items there (D-095).
            var here = (uint)Plugin.ClientState.TerritoryType;
            var ranks = new Dictionary<uint, long?>();
            foreach (var item in items.Where(i => !i.Hq && !settings.VendorItemsOnMarket))
            {
                if (VendorChoice.Choose(plugin.Vendors.OffersFor(item.ItemId), here, Travel.Preferred,
                        t => ranks.TryGetValue(t, out var r) ? r : ranks[t] = Travel.TeleportRank(t)) is not { } npc) continue;
                ledger.VendorPrices[item.Id] = (npc.Price, $"{npc.NpcName} ({npc.Place.Zone})");
                plugin.Decisions.Record("Buy", "NPC price applies", $"{npc.NpcName} in {npc.Place.Zone} sells at " +
                    $"{npc.Price:N0} gil; only listings cheaper per unit, tax included, will be bought. To buy it on " +
                    "the board anyway, turn on Settings > Buying > Buy vendor items on the market board.", item.Name);
            }
            foreach (var m in merged.Where(m => m.Sources.Count > 1))
                plugin.Decisions.Record("Buy", "Combined", $"{m.Sources.Count} entries ({string.Join(", ",
                    m.Sources.Select(s => settings.GroupOf(s)?.Name ?? "ungrouped"))}) buy together: " +
                    $"{(m.Item.KeepInStock ? "keep" : "buy")} {m.Item.Quantity:N0}, " + CombinedLimits(m.Item) + ".", m.Item.Name);
            var steps = new List<RunStep>();
            // Automatic limits first (D-094): nothing is searched for until every Auto entry has one or has been told why not.
            var autos = items.Where(i => i.Limits == LimitMode.Auto).ToArray();
            autoFetch = null; noLimit.Clear();
            autoCancel?.Cancel(); autoCancel?.Dispose();
            autoCancel = CancellationTokenSource.CreateLinkedTokenSource(plugin.Halt.Token);
            if (autos.Length > 0)
                steps.Add(new("Work out automatic limits", () => { Guard(); return WorkOutLimits(autos); },
                    AutoLimits.FetchDeadline(autos.Length)));
            // Where each item is for sale, from a scan young enough to trust (D-098): no search, and no hop, for an item
            // Universalis showed no listings of on that world.
            listedWorlds.Clear(); cheapestLeft.Clear(); notListedNoted.Clear();
            stopItems = stops;
            if (plugin.Shopping.FreshListings(items.Select(i => (i, ScanBasis.Of(i, Basis(i))))) is { Count: > 0 } scanned)
            {
                foreach (var (key, there) in scanned) listedWorlds[key] = there;
                plugin.Decisions.Record("Buy", "Using the price scan", $"Listings per world from the scan " +
                    $"{(DateTimeOffset.UtcNow - plugin.Shopping.ScannedAt!.Value).TotalMinutes:N0} min ago decide where each item " +
                    "is searched for, and which worlds are worth travelling to.");
            }
            // Every run opens the board itself (user decision 2026-11-28, D-124): it walks to one in this zone, and with
            // none here it teleports to a city whose board is known, at the usual fee. A route that travels needed this
            // already, since it arrives at the aetheryte, out of the board's reach (D-117).
            const bool moves = true;
            foreach (var world in route)
            {
                var id = world;
                if (id != current)
                {
                    var name = worlds.First(w => w.RowId == id).Name.ExtractText();
                    steps.Add(new("Close board for travel", () =>
                    { Guard(); return !WantedAt(id) || game.Close() ? StepResult.Done : StepResult.Wait; }, TimeSpan.FromSeconds(10)));
                    // Leave from a city with a known board, or the visit lands where there is none (D-087).
                    steps.Add(new("Reach a market city", () =>
                    { Guard(); return !WantedAt(id) ? StepResult.Done : travel.ReachMarketCity(); }, TimeSpan.FromMinutes(2)));
                    steps.Add(new("Walk to the aetheryte", () =>
                    { Guard(); return !WantedAt(id) ? StepResult.Done : travel.ReachAetheryte(); }, TimeSpan.FromMinutes(2)));
                    // Nothing left to buy there means nothing to travel for: skip the hop rather than pay for a pointless one.
                    steps.Add(new("Travel to " + name, () =>
                    {
                        Guard();
                        if (WantedAt(id)) return travel.ChangeWorld(id);
                        if (!skipNoted.Add(id)) return StepResult.Done;
                        plugin.Decisions.Record("Buy", "World skipped", $"Not travelling to {name}: every entry is " +
                            "satisfied, out of run budget at the cheapest price seen, or has no listings there in the last scan.");
                        return StepResult.Done;
                    }, TimeSpan.FromMinutes(10)));
                }
                steps.Add(new("Open nearby market board", () =>
                { Guard(id); return WantedAt(id) ? travel.OpenNearbyBoard(game, moves) : StepResult.Done; },
                    TimeSpan.FromMinutes(2)));
                // An approved route buys only what it planned for this world; otherwise every entry is tried everywhere.
                foreach (var item in stops == null ? items : stops.GetValueOrDefault(id, []))
                    AddItemStep(steps, item, id);
            }
            // Leave the board as we found it: closed, whether or not anything was bought (D-063).
            steps.Add(new("Close market board", () => { Guard(); return game.Close() ? StepResult.Done : StepResult.Wait; },
                TimeSpan.FromSeconds(15)));
            // Home is on another data centre while visiting: world visits cannot reach it, so the player goes back.
            if (plan?.Travels == true && settings.ReturnHome && !visiting)
            {
                var home = Worlds.Home;
                steps.Add(new("Close board", () => { Guard(); return game.Close() ? StepResult.Done : StepResult.Wait; }, TimeSpan.FromSeconds(10)));
                steps.Add(new("Walk to the aetheryte", () => { Guard(); return travel.ReachAetheryte(); }, TimeSpan.FromMinutes(2)));
                steps.Add(new("Return home", () => { Guard(); return travel.ChangeWorld(home); }, TimeSpan.FromMinutes(10)));
            }
            if (plan != null)
                plugin.Decisions.Record("Buy", "Route approved", $"Run budget {budget:N0} gil, approved for this run only " +
                    $"(proposed: {(plugin.Shopping.Proposal is { } proposed ? proposed.ToString("N0") : "none")}; saved limit: " +
                    $"{(settings.MaxSpendPerRun > 0 ? settings.MaxSpendPerRun.ToString("N0") : "none")}). " +
                    plugin.Shopping.Describe(plan));
            else
                plugin.Decisions.Record("Buy", "Buying here", $"This world only, on the saved run budget of {budget:N0} gil." +
                    (game.Ready ? "" : " The market board is not open: I walk to one in this zone, or teleport to a city " +
                                       "whose board I know, at the usual fee."));
            runner.Start(steps); wasRunning = true;
            // Used up from here on, however the run ends: buying the same list again needs a new scan and approval (D-130).
            if (plan != null) plugin.Shopping.Offer.Use();
        }
        catch (Exception ex) { travel.Stop(); plugin.Decisions.Record("Buy run", "Not started", ex.Message); Plugin.ChatGui.PrintError(ex.Message, "AutoTataru", null); }
    }

    /// <summary>What an automatic limit for this entry depends on, as this run sees it (D-130).</summary>
    private LimitBasis Basis(BuyItem item) => new(dataCentre, plugin.Settings.Buying.ImportMarginPercent,
        ledger!.VendorPrices.TryGetValue(item.Id, out var npc) ? npc.Price : null);

    /// <summary>Refusals in a row, for one entry on one world, before it is left alone.</summary>
    private const int MostRefusals = 3;

    private void AddItemStep(List<RunStep> steps, BuyItem item, uint world)
    {
        var searched = false; var searchedAt = DateTimeOffset.MinValue; var notedStocked = false;
        BuyListing? pending = null; uint beforeCount = 0; uint beforeGil = 0; var submittedAt = DateTimeOffset.MinValue;
        var purchases = 0; var refusals = 0;
        BuyListing? clicked = null; // the listing whose row was clicked, until its confirmation is answered
        steps.Add(new($"Buy {item.Name} ({(item.Hq ? "HQ" : "NQ")})", () =>
        {
            Guard(world);
            if (pending != null)
            {
                var now = DateTimeOffset.UtcNow;
                var refusal = game.RefusalSince(item.ItemId, submittedAt);
                switch (PurchaseOutcome.Judge(new(pending.Quantity, pending.Total, beforeCount, beforeGil),
                            game.InventoryBusy() ? null : (game.Count(item.ItemId, item.Hq), game.Gil),
                            now - submittedAt, refusal is { } answer ? now - answer.At : null))
                {
                    case PurchaseVerdict.Bought:
                        plugin.Decisions.Record("Buy", "Observed complete", $"{pending.Quantity} units; {pending.Total:N0} gil including tax; world {world}. Inventory and gil verified.", item.Name);
                        Receipt.Add(item.Name, item.Hq, pending.Quantity, pending.Total, "gil", item.KeepInStock);
                        pending = null; unverified = null; searched = false; refusals = 0;
                        break;
                    case PurchaseVerdict.Refused:
                        // The game's own error for this item, and nothing changed (D-131): not bought, so look again.
                        ledger!.ReleaseRefused(item, pending);
                        plugin.Decisions.Record("Buy", "Refused by the game", $"The game answered with message {refusal!.Value.Error} " +
                            $"for {pending.Quantity:N0} at {pending.UnitPrice:N0} gil/unit; your bags and gil did not change, so it was not " +
                            "bought. That listing is not tried again.", item.Name);
                        pending = null; unverified = null; searched = false; refusals++;
                        break;
                    case PurchaseVerdict.Unknown:
                        throw new TimeoutException("Purchase confirmation timed out. Inspect inventory/gil before restarting; no automatic retry.");
                }
                return StepResult.Wait;
            }
            if (game.InventoryBusy()) return StepResult.Wait;
            if (refusals >= MostRefusals)
            {
                plugin.Decisions.Record("Buy", "Skipped", $"The game refused {refusals} purchases of it in a row on {WorldName(world)}; " +
                    "left alone here.", item.Name);
                return StepResult.Done;
            }
            var remaining = Remaining(item);
            if (remaining <= 0)
            {
                // A stock entry that is already full buys nothing; say so, or the run looks like it did nothing.
                if (item.KeepInStock && !notedStocked)
                {
                    notedStocked = true;
                    plugin.Decisions.Record("Buy", "Stocked",
                        $"Holding {Held(item):N0} of the {item.Quantity:N0} to keep; nothing to buy.", item.Name);
                }
                return StepResult.Done;
            }
            if (!searched && !ListedOn(item, world))
            {
                // 16:18 live: ten seconds per board waiting for an item that was not for sale there (D-098).
                if (notListedNoted.Add((item.Id, world)))
                    plugin.Decisions.Record("Buy", "Skipped", $"Not searched: the price scan found no listings of it on " +
                        $"{WorldName(world)} (Universalis data can lag; press Shop again to refresh).", item.Name);
                return StepResult.Done;
            }
            if (!searched && Unbuyable(item, world) is { } unbuyable)
            {
                // 17:37 live: a hop to Cactuar with 2,895 left, where the smallest Yak Milk stack cost about 17,293 (D-100).
                if (notListedNoted.Add((item.Id, world)))
                    plugin.Decisions.Record("Buy", "Skipped", $"Not searched: per the price data, {unbuyable}.", item.Name);
                return StepResult.Done;
            }
            if (!searched && !Affordable(item))
            {
                plugin.Decisions.Record("Buy", "Skipped", $"Not searched: the {ledger!.Left:N0} gil left in the run budget " +
                    $"cannot buy one unit at {cheapestLeft[item.Id]:N0}, the cheapest seen so far.", item.Name);
                return StepResult.Done;
            }
            if (!searched)
            {
                if (DateTimeOffset.UtcNow - searchedAt < TimeSpan.FromSeconds(1)) return StepResult.Wait;
                if (game.Search(item.ItemId, item.Name) != StepResult.Done) return StepResult.Wait;
                if (game.ShowedNothing is { } why)
                {
                    plugin.Decisions.Record("Buy", "Skipped", $"Nothing bought: {why}.", item.Name);
                    return StepResult.Done;
                }
                searched = true; searchedAt = DateTimeOffset.UtcNow;
                return StepResult.Wait;
            }
            if (DateTimeOffset.UtcNow - searchedAt < TimeSpan.FromSeconds(2)) return StepResult.Wait;
            // Once a row is clicked its question is on the way: stay with that listing. Choosing again could name another
            // one, or none at all, and leave the question open (D-130). The ledger checks every limit again before "Yes".
            var choice = game.RowClicked ? clicked : null;
            if (choice == null)
            {
                var listings = game.Listings(item.ItemId);
                if (listings == null) return StepResult.Wait;
                // The cheapest unit still on this board, tax included: once the run budget cannot cover one, travelling on for
                // this item is pointless (D-098; 16:20 live, a hop with 439 gil left against a 498 cheapest).
                if (listings.Where(l => l.Hq == item.Hq && !l.Mannequin && l.Quantity > 0 && l.UnitPrice > 0)
                        .Select(l => decimal.Ceiling((decimal)l.Total / l.Quantity)).DefaultIfEmpty(-1).Min() is var unit and >= 0)
                    cheapestLeft[item.Id] = unit;
                choice = ledger!.Choose(item, listings, game.Gil, game.FreeSlots, remaining);
                if (choice == null)
                {
                    plugin.Decisions.Record("Buy", "Skipped", "Nothing bought: " +
                        ledger.Explain(item, listings, game.Gil, game.FreeSlots, remaining), item.Name);
                    return StepResult.Done;
                }
                clicked = choice;
            }
            if (!game.Purchase(choice, item.Name, () =>
            {
                Guard(world, spending: true);
                if (purchases++ >= 100) throw new InvalidOperationException("Purchase operation limit reached.");
                beforeCount = game.Count(item.ItemId, item.Hq); beforeGil = game.Gil;
                ledger!.Reserve(item, choice, beforeGil, game.FreeSlots, remaining);
                pending = choice; submittedAt = DateTimeOffset.UtcNow;
                unverified = (item.Name, choice.Quantity, choice.Total);
            })) return StepResult.Wait;
            plugin.Decisions.Record("Buy", "Submitted", $"Listing {choice.ListingId}: {choice.Quantity} at {choice.UnitPrice:N0} gil/unit, tax {choice.Tax:N0}; reserved total {choice.Total:N0}.", item.Name);
            if (ledger!.Overrun > 0 && !overrunNoted)
            {
                // Always said, including in chat: the run budget is a guardrail, and this is the one time it gives way (D-101).
                overrunNoted = true;
                var message = $"Went {ledger.Overrun:N0} gil over the run budget to complete {item.Name} with its final " +
                              $"stack ({choice.Quantity:N0} for {choice.Total:N0}). This is allowed once per run; " +
                              "Settings > Buying can turn it off.";
                plugin.Decisions.Record("Buy", "Run budget exceeded", message, item.Name);
                Plugin.ChatGui.Print(message, "AutoTataru", null);
            }
            return StepResult.Wait;
        }, TimeSpan.FromMinutes(5)));
    }

    private readonly HashSet<uint> skipNoted = [];

    private Task<List<(Guid Id, uint? Ceiling, string Reason, WorldListings? Listed)>>? autoFetch;
    private CancellationTokenSource? autoCancel;

    /// <summary>
    /// Gives every Auto entry its limits for this run (D-094): a price the scan worked out in the last 20 minutes is
    /// reused, anything else is fetched from Universalis (the data centre, recent sales) in the background. An entry with no
    /// usable price gets no limit and so buys nothing; the log says why. The budget is set here, from the units still
    /// wanted at the start of the run.
    /// </summary>
    private StepResult WorkOutLimits(BuyItem[] autos)
    {
        if (autoFetch == null)
        {
            var margin = plugin.Settings.Buying.ImportMarginPercent;
            var fetch = new List<(Guid Id, uint ItemId, bool Hq, uint? Npc, uint Cap)>();
            // An entry already stocked or satisfied buys nothing, so it needs no price (16:14 live: Fire Crystal).
            foreach (var item in autos.Where(i => Remaining(i) > 0))
            {
                if (plugin.AutoLimitBook.GetFresh(item.ItemId, item.Hq, Basis(item)) is { } fresh)
                    ApplyLimit(item, fresh.Ceiling, $"{fresh.Reason} (worked out {(DateTimeOffset.UtcNow - fresh.At).TotalMinutes:N0} min ago)");
                else
                    fetch.Add((item.Id, item.ItemId, item.Hq,
                        ledger!.VendorPrices.TryGetValue(item.Id, out var npc) ? npc.Price : null, item.MaxUnitPrice));
            }
            if (fetch.Count == 0) { ReportNoLimits(); return StepResult.Done; }
            var token = autoCancel!.Token;
            var scope = dataCentre; // fixed at run start; the fetch runs off the game thread
            autoFetch = Task.Run(async () =>
            {
                var results = new List<(Guid, uint?, string, WorldListings?)>();
                var failures = 0; var last = "";
                foreach (var f in fetch)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        // Several failures in a row are Universalis, not one item: do not make the player wait for each (D-130).
                        if (failures >= AutoLimits.GiveUpAfterFailures) throw new InvalidOperationException("not asked: " + last);
                        var market = await plugin.PricingCommand.GetMarketAsync(f.ItemId, f.Hq, 20, token, scope).ConfigureAwait(false);
                        var ceiling = AutoLimits.Ceiling(market, f.Hq, margin, f.Npc, DateTimeOffset.UtcNow, out var why);
                        // The same data says where it is listed and what the cheapest stack within limits costs on each
                        // world (D-098, D-100); Universalis returns every listing. Typed caps apply on top.
                        var listed = WorldListings.From(market.Data.Listings ?? [], f.Hq,
                            ceiling is { } c ? AutoLimits.Capped(c, f.Cap) : 1u, f.Npc);
                        results.Add((f.Id, ceiling, why, listed));
                        failures = 0;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex) // a request that timed out also lands here: it is this item's failure, not the run's
                    {
                        if (++failures <= AutoLimits.GiveUpAfterFailures) last = ex.Message;
                        // A failed request must not become a guess: no price, no limit, nothing bought.
                        results.Add((f.Id, f.Npc, f.Npc is { } npc
                            ? $"Universalis request failed ({ex.Message}); capped at the NPC's {npc:N0}."
                            : $"Universalis request failed ({ex.Message}); no automatic limit this run.", null));
                    }
                }
                return results;
            }, token);
            return StepResult.Wait;
        }
        if (!autoFetch.IsCompleted) return StepResult.Wait;
        if (!autoFetch.IsCompletedSuccessfully)
            throw new InvalidOperationException("Working out automatic limits failed or was cancelled; nothing was bought.");
        foreach (var (id, ceiling, reason, listed) in autoFetch.Result)
        {
            var item = autos.First(i => i.Id == id);
            plugin.AutoLimitBook.Record(item.ItemId, item.Hq, ceiling, reason, Basis(item));
            ApplyLimit(item, ceiling, reason);
            if (listed != null) listedWorlds[(item.ItemId, item.Hq)] = listed;
        }
        autoFetch = null;
        ReportNoLimits();
        return StepResult.Done;
    }

    private static string CombinedLimits(BuyItem item)
    {
        var ceiling = item.MaxUnitPrice > 0 ? item.MaxUnitPrice.ToString("N0") : null;
        var budget = item.MaxSpend > 0 ? item.MaxSpend.ToString("N0") : null;
        if (item.Limits == LimitMode.Manual) return $"ceiling {ceiling ?? "none"}, budget {budget ?? "none"}";
        return ceiling == null && budget == null ? "automatic limits"
            : $"automatic limits, capped at {(ceiling != null ? $"ceiling {ceiling}" : "")}" +
              $"{(ceiling != null && budget != null ? " and " : "")}{(budget != null ? $"budget {budget}" : "")}";
    }

    /// <summary>Entries this run could not give an automatic limit, gathered for one chat line.</summary>
    private readonly List<(string Name, bool Failed)> noLimit = [];

    /// <summary>
    /// Most players do not keep the Dalamud log open, so an item skipped for want of an automatic limit is also said in
    /// chat: once per run, naming every such item and why, with what to do about it.
    /// </summary>
    private void ReportNoLimits()
    {
        if (noLimit.Count == 0) return;
        var thin = noLimit.Where(n => !n.Failed).Select(n => n.Name).ToList();
        var failed = noLimit.Where(n => n.Failed).Select(n => n.Name).ToList();
        if (thin.Count > 0)
            Plugin.ChatGui.Print($"Not buying {string.Join(", ", thin)} this run: too few sales on {dataCentre} in the last 14 " +
                "days to set an automatic price limit. Set your own ceiling and budget in the Buy List to buy " +
                (thin.Count == 1 ? "it." : "them."), "AutoTataru", null);
        if (failed.Count > 0)
            Plugin.ChatGui.Print($"Not buying {string.Join(", ", failed)} this run: the price check with Universalis " +
                "failed, so no automatic limit could be set. Try again shortly, or set your own limits.", "AutoTataru", null);
        noLimit.Clear();
    }

    private void ApplyLimit(BuyItem item, uint? ceiling, string reason)
    {
        if (ceiling is not { } c)
        {
            plugin.Decisions.Record("Buy", "Auto limits", reason + " This entry buys nothing this run.", item.Name);
            noLimit.Add((item.Name, reason.StartsWith("Universalis request failed", StringComparison.Ordinal)));
            return;
        }
        var wanted = Math.Max(0, Remaining(item));
        var budget = AutoLimits.Budget(c, wanted);
        ledger!.AutoLimits[item.Id] = (c, budget);
        var caps = item.MaxUnitPrice > 0 || item.MaxSpend > 0
            ? $" Your caps apply on top: {(item.MaxUnitPrice > 0 ? $"ceiling {item.MaxUnitPrice:N0}" : "no ceiling cap")}, " +
              $"{(item.MaxSpend > 0 ? $"budget {item.MaxSpend:N0}" : "no budget cap")}."
            : "";
        plugin.Decisions.Record("Buy", "Auto limits",
            $"{reason} Ceiling {c:N0} gil/unit; budget {budget:N0} for the {wanted:N0} still wanted, tax included.{caps}", item.Name);
    }

    /// <summary>A purchase that was submitted but never verified, so a stop can say what is in doubt (D-085).</summary>
    private (string Item, uint Quantity, ulong Total)? unverified;

    /// <summary>True while any enabled entry still wants units; false once the whole list is satisfied.</summary>
    /// <summary>
    /// True while some entry planned for <paramref name="world"/> can still buy there: it wants units, has limits (an
    /// Auto entry without one buys nothing, D-094), the run budget covers one unit at the cheapest price seen, and
    /// the last scan showed listings of it on that world (D-098).
    /// </summary>
    private bool WantedAt(uint world) => (stopItems == null ? active : stopItems.GetValueOrDefault(world, [])).Any(i =>
        i.SkipReason() == null && Remaining(i) > 0 &&
        (i.Limits == LimitMode.Manual || ledger!.AutoLimits.ContainsKey(i.Id)) &&
        Affordable(i) && ListedOn(i, world) && Unbuyable(i, world) == null);

    /// <summary>
    /// Where each item and quality is listed, and its cheapest stack within limits per world: from a fresh scan, or from
    /// the automatic-limit fetch (D-098, D-100).
    /// </summary>
    private readonly Dictionary<(uint, bool), WorldListings> listedWorlds = [];
    private Dictionary<uint, BuyItem[]>? stopItems;
    private readonly Dictionary<Guid, decimal> cheapestLeft = [];
    private readonly HashSet<(Guid, uint)> notListedNoted = [];

    /// <summary>Listed there in a fresh scan, or unknown (no scan, or the item was not in it): only a known "no" skips.</summary>
    private bool ListedOn(BuyItem item, uint world) =>
        !listedWorlds.TryGetValue((item.ItemId, item.Hq), out var there) || there.Worlds.Contains((int)world);

    /// <summary>
    /// Known to have nothing buyable there: listed, but no stack within limits, or none the budget left covers and none
    /// that would complete the order while the one run-budget overrun is still available (D-101).
    /// </summary>
    private string? Unbuyable(BuyItem item, uint world)
    {
        if (!listedWorlds.TryGetValue((item.ItemId, item.Hq), out var there) || !there.Worlds.Contains((int)world)) return null;
        if (!there.Stacks.TryGetValue((int)world, out var stacks)) return $"no listing within this entry's limits on {WorldName(world)}";
        if (stacks.Any(s => s.Total <= ledger!.Left)) return null;
        var remaining = Remaining(item);
        if (ledger!.FinalStackAvailable && stacks.Any(s => s.Quantity >= remaining && s.Quantity <= item.OvershootLimit(remaining)))
            return null;
        return $"its cheapest stack within limits on {WorldName(world)} costs about {stacks.Min(s => s.Total):N0}, over the " +
               $"{ledger.Left:N0} left in the run budget" +
               (ledger.FinalStackAvailable ? ", and no stack there would complete the order" : "");
    }

    /// <summary>
    /// The run budget still covers one unit at the cheapest price seen for this item, or none has been seen yet. While the
    /// one final-stack overrun is unused, a board's unit price cannot rule out a completing stack, so it is not used to
    /// skip; the price data (<see cref="Unbuyable"/>) still is (D-101).
    /// </summary>
    private bool Affordable(BuyItem item) => ledger!.FinalStackAvailable ||
        !cheapestLeft.TryGetValue(item.Id, out var unit) || ledger.Left >= unit;

    private bool overrunNoted;

    private static string WorldName(uint id) =>
        Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.World>().GetRowOrDefault(id)?.Name.ExtractText() ?? $"world {id}";

    /// <summary>The merged entries this run buys, fixed at start; the settings guard stops the run if the list changes.</summary>
    private BuyItem[] active = [];

    /// <summary>
    /// Units still wanted. A stock entry counts what is already held, so a run tops up the shortfall and buys nothing
    /// when the shelf is full; a plain entry counts only what this run bought (D-062).
    /// </summary>
    private int Remaining(BuyItem item) => item.Quantity -
        (int)Math.Min(item.KeepInStock ? Held(item) : ledger!.Quantity(item), int.MaxValue);

    /// <summary>Live bags and crystals plus the saddlebag and retainer baseline fixed at start (D-089).</summary>
    private long Held(BuyItem item) => game.Count(item.ItemId, item.Hq) + baseline.GetValueOrDefault((item.ItemId, item.Hq));

    private Dictionary<(uint, bool), long> baseline = [];

    private bool boardWasOpen;

    /// <summary>
    /// Learns a board position when the player opens a board by hand (M18e, D-123), so a route can travel without a
    /// first buy at a board. Once per opening, and never during a run: a run learns the board it opens itself.
    /// </summary>
    private void LearnOpenedBoard()
    {
        var open = game.Ready;
        if (open && !boardWasOpen && !Running) travel.RememberOpenedBoard();
        boardWasOpen = open;
    }

    public void Update()
    {
        runner.Tick();
        LearnOpenedBoard();
        if (!Running) Finish();
    }

    /// <summary>Tidies up once after a run has ended, whoever ended it, and says what is in doubt and what was bought.</summary>
    private void Finish()
    {
        if (wasRunning)
        {
            wasRunning = false;
            EndedEarly = runner.Status != "Complete";
            travel.Stop();
            autoCancel?.Cancel();
            autoFetch = null;
            // Stopping between the confirmation and the inventory check leaves a purchase whose outcome we do not
            // know. Say so plainly rather than leaving the reserved figure to be interpreted (D-085).
            if (unverified is { } doubt)
            {
                plugin.Decisions.Record("Buy", "Unverified purchase",
                    $"{doubt.Quantity:N0} {doubt.Item} for {doubt.Total:N0} gil was confirmed but never checked against " +
                    "your inventory and gil. It may or may not have gone through; check before restarting. Nothing is retried.",
                    doubt.Item);
                Plugin.ChatGui.PrintError($"Stopped just after buying {doubt.Quantity:N0} {doubt.Item} for " +
                    $"{doubt.Total:N0} gil. Check your inventory and gil: that purchase was never verified.", "AutoTataru", null);
                unverified = null;
            }
            if (EndedEarly && Receipt.AfterEarlyStop() is { } bought)
            {
                plugin.Decisions.Record("Buy", "Bought before the stop", bought);
                Plugin.ChatGui.Print(bought, "AutoTataru", null);
            }
        }
    }

    /// <summary>
    /// Ends a run from outside, such as an unload. The unverified-purchase warning is given here too: it used to be lost
    /// when the plugin was unloaded or updated in the seconds after a purchase (D-130).
    /// </summary>
    public void Stop()
    {
        runner.Stop("Stopped; inspect last purchase before restarting");
        Finish();
        travel.Stop(); // again when no run was active: "Retry travel stop" comes here
        autoCancel?.Cancel();
    }
    public void Dispose() => game.Dispose();
}
