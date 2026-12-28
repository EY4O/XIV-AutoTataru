using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Game.ClientState.Conditions;
using MarketPilot.Core.Config;
using MarketPilot.Core.Shops;
using MarketPilot.Core.Tasks;
using MarketPilot.Game;

namespace MarketPilot.Tasks;

/// <summary>
/// Buys currency-shop entries of the Buy List from an NPC, on one approval (M20c, D-128). Stop 1 of two: the NPC must
/// be in the zone the character is in; the teleport comes next.
/// <para>
/// Guardrails: the run never spends more of a currency than the totals the player approved; the question is checked
/// for item id, quantity and cost before "Yes", and answered "No" otherwise; after each exchange the item count must
/// rise and the currency must fall by the exact amounts, or the run halts and retries nothing; any window that the
/// recordings did not show halts the run (D-127).
/// </para>
/// </summary>
public sealed class CurrencyRun
{
    private readonly Plugin plugin;
    private readonly CurrencyShopGame game;
    private readonly Travel travel;
    private readonly TaskRunner runner;
    private CurrencyLedger? ledger;
    private IReadOnlyDictionary<uint, uint> approved = new Dictionary<uint, uint>();
    private readonly Dictionary<Guid, int> bought = [];
    private Dictionary<(uint, bool), long> baseline = [];
    private ulong character;
    private uint territory;
    private readonly SettingsGuard settingsGuard;
    private bool wasRunning;
    private bool oneAtATime;
    private (string Item, int Quantity, string Cost)? unverified;
    private CurrencyRunPlan preview = CurrencyRunPlan.Empty;
    private DateTimeOffset previewAt;

    /// <summary>What the current or last run has verifiably exchanged (D-130).</summary>
    public RunReceipt Receipt { get; } = new();

    /// <summary>The last run ended before its list was done.</summary>
    public bool EndedEarly { get; private set; }

    public bool Running => runner.Running;
    public string Status => travel.CleanupError ?? runner.Status;

    public CurrencyRun(Plugin plugin)
    {
        this.plugin = plugin; runner = new(plugin.Halt); game = new(plugin); travel = new(plugin);
        settingsGuard = new(Config, () => plugin.SettingsRevision);
        runner.Changed += status => plugin.Decisions.Record("Currency run", status, "Reserved so far: " + SpentText() + ".");
    }

    private string Config() => JsonSerializer.Serialize(plugin.Settings.Buying);

    /// <summary>What the run has reserved of each approved currency, for the status line and the log.</summary>
    public string SpentText() => approved.Count == 0 || ledger == null ? "nothing"
        : string.Join(", ", approved.Select(a => $"{ledger.Spent(a.Key):N0} of {a.Value:N0} {plugin.CurrencyShops.CurrencyName(a.Key)}"));

    /// <summary>
    /// What a run would do now, for the approval in the Buy List. Read-only: sheets, counters and the object table.
    /// </summary>
    public CurrencyRunPlan Preview()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - previewAt < TimeSpan.FromMilliseconds(500)) return preview;
        previewAt = now;
        return preview = Plan(null);
    }

    /// <summary>
    /// The Buy List as a currency run sees it, for the recorder's file: without it a recording cannot say why no
    /// approval was offered (the test of 2026-11-28).
    /// </summary>
    public IReadOnlyList<string> Describe()
    {
        var items = plugin.Settings.Buying.Items;
        var lines = new List<string>
        {
            $"Buy List: {items.Count(i => i.Source == BuySource.Market):N0} market entr(ies), " +
            $"{items.Count(i => i.Source == BuySource.CurrencyShop):N0} currency-shop entr(ies); Buying is " +
            (plugin.Settings.Buying.Enabled ? "on" : "off") + $"; halted: {plugin.Halt.IsHalted}.",
        };
        var plan = Plan(null);
        foreach (var stop in plan.Stops)
            lines.Add($"  {stop.Request.Name}: wanted {stop.Wanted:N0}, planned {stop.Planned:N0}" +
                (stop.Skip is { } skip ? ". Not bought: " + skip : $" at {stop.Request.NpcName} ({stop.Request.Zone})" +
                    (stop.Request.Route.Length > 0 ? ". Route: " + stop.Request.Route : "")));
        lines.Add($"  Aethernet through Lifestream: {(Travel.AethernetAvailable() ? "available" : "not available")}; {aethernet.Points.Count:N0} aetheryte points known.");
        if (plan.Stops.Count == 0) lines.Add("  No currency-shop entry: the Currency shops block does not show.");
        return lines;
    }

    /// <param name="legs">Filled with where each planned entry's NPC stands and how to get there, for the run.</param>
    private CurrencyRunPlan Plan(Dictionary<(uint, bool), long>? stored, Dictionary<Guid, Leg>? legs = null)
    {
        var settings = plugin.Settings.Buying;
        var shops = plugin.CurrencyShops;
        // Every currency-shop entry, also one that is off: the block then shows, and says why that entry is not bought.
        var entries = settings.Items.Where(i => i.Source == BuySource.CurrencyShop).ToList();
        if (entries.Count == 0 || plugin.CurrentCharacter == null) return CurrencyRunPlan.Empty;
        _ = shops.Index; // starts the background read when nothing has yet
        var here = (uint)Plugin.ClientState.TerritoryType;
        // The aethernet goes through Lifestream; asked at most every 5 seconds, since the block is drawn every frame.
        if (DateTimeOffset.UtcNow - canAethernetAt > TimeSpan.FromSeconds(5))
        { canAethernet = Travel.AethernetAvailable(); canAethernetAt = DateTimeOffset.UtcNow; }
        var requests = new List<CurrencyRequest>();
        foreach (var item in entries)
        {
            CurrencyRequest Blocked(string why, ShopEntry? entry = null, uint npc = 0, string npcName = "", string zone = "") =>
                new(item.Id, item.Name, item.ItemId, item.Hq, 0,
                    entry ?? new ShopEntry(item.ShopId, item.ShopEntry, "", item.ItemId, item.Hq, 1, []), null, npc, npcName, zone, why);

            if (item.SkipReason() is { } invalid) { requests.Add(Blocked(invalid)); continue; }
            if (settings.GroupOf(item) is { Enabled: false } group) { requests.Add(Blocked($"Group \"{group.Name}\" is off.")); continue; }
            if (!shops.Ready) { requests.Add(Blocked(shops.Status)); continue; }
            if (shops.OfferOf(item) is not { } offer)
            { requests.Add(Blocked("The exchange this entry chose is no longer in the game data. Remove the entry and add it again.")); continue; }
            if (offer.Costs is not { } costs) { requests.Add(Blocked(offer.Unsupported ?? "This exchange is not supported.", offer.Entry)); continue; }
            if (offer.UsesScripIndex)
            { requests.Add(Blocked("The scrip that this exchange asks for is not confirmed against a shop window yet, so I do not buy it.", offer.Entry)); continue; }
            if (shops.Locked(offer.Entry) is { } locked) { requests.Add(Blocked(locked, offer.Entry)); continue; }
            if (CurrencyRunPlanner.NotRecorded(offer.Entry, costs) is { } notRecorded) { requests.Add(Blocked(notRecorded, offer.Entry)); continue; }

            // The NPC to visit: one in this zone when there is one, else the one that is cheapest to teleport near (D-129).
            (ShopNpc Npc, MarketPilot.Core.Vendors.VendorPlace Place, PlaceRoute? Route, long Rank)? pick = null;
            foreach (var candidate in offer.Npcs)
                foreach (var where in candidate.Places)
                {
                    var route = PlaceRoutes.Choose(where.TerritoryId, where.X, where.Z, aethernet.Points, canAethernet, id => Cost(id) != null);
                    long rank;
                    if (where.TerritoryId == here) rank = -1;
                    else if (route == null) continue;
                    else rank = Cost(route.Teleport.Id) ?? uint.MaxValue;
                    if (pick == null || rank < pick.Value.Rank) pick = (candidate, where, route, rank);
                }
            if (pick is not { } chosen)
            {
                var elsewhere = offer.Npcs.FirstOrDefault(n => n.Places.Count > 0);
                requests.Add(elsewhere == null
                    ? Blocked($"No position is known for {string.Join(" or ", offer.Npcs.Take(3).Select(n => n.Name))}. Walk near the NPC once.", offer.Entry)
                    : Blocked($"{elsewhere.Name} is in {string.Join(" or ", elsewhere.Places.Select(p => p.Zone).Distinct())}, and I know no " +
                              "aetheryte near it that you can teleport to. Go to that zone yourself; I then walk to the NPC.", offer.Entry,
                              elsewhere.NpcId, elsewhere.Name, elsewhere.Places[0].Zone));
                continue;
            }
            var place = chosen.Place;
            legs?.TryAdd(item.Id, new(place.TerritoryId, new Vector3(place.X, place.Y, place.Z), chosen.Route));
            requests.Add(new(item.Id, item.Name, item.ItemId, item.Hq, UnitsWanted(item, stored), offer.Entry, costs, chosen.Npc.NpcId,
                chosen.Npc.Name, place.Zone, null, place.TerritoryId,
                place.TerritoryId == here || chosen.Route == null ? "" : RouteText(chosen.Route, here)));
        }
        return CurrencyRunPlanner.Plan(requests, shops.Held);
    }

    /// <summary>Where one entry's NPC stands and how the run gets near it.</summary>
    private sealed record Leg(uint Territory, Vector3 Spot, PlaceRoute? Route);

    private readonly AethernetCatalog aethernet = new();
    private readonly Dictionary<uint, (uint? Gil, DateTimeOffset At)> fees = [];
    private bool canAethernet;
    private DateTimeOffset canAethernetAt;

    /// <summary>
    /// The teleport fee to a main aetheryte, or null when the player cannot teleport there. The game is asked at most
    /// once a minute for each aetheryte, since the block is drawn every frame; the fee paid is logged at the teleport.
    /// </summary>
    private uint? Cost(uint aetheryteId)
    {
        var now = DateTimeOffset.UtcNow;
        if (fees.TryGetValue(aetheryteId, out var known) && now - known.At < TimeSpan.FromSeconds(60)) return known.Gil;
        var gil = Travel.TeleportCost(aetheryteId);
        fees[aetheryteId] = (gil, now);
        return gil;
    }

    private string RouteText(PlaceRoute route, uint here)
    {
        var fee = Cost(route.Teleport.Id) is { } gil ? gil == 0 ? "free" : $"{gil:N0} gil" : "fee not known";
        var teleport = here == route.Teleport.Territory ? "" : $"I teleport to {route.Teleport.Name} ({fee})";
        var shard = route.Shard == null ? "" : (teleport.Length > 0 ? ", take the aethernet to " : "I take the aethernet to ") + route.Shard.Name;
        return $"{teleport}{shard}, then walk about {route.WalkFrom:N0} yalms.";
    }

    /// <summary>
    /// Units still wanted. A stock entry counts what is held: bags live, the saddlebag and retainers from the reading
    /// fixed at the start of a run (D-089), or the last reading for the preview. A plain entry counts what this run
    /// bought; in the preview, which is not a run, it wants its whole quantity (D-062).
    /// </summary>
    private int UnitsWanted(BuyItem item, Dictionary<(uint, bool), long>? stored)
    {
        if (!item.KeepInStock) return stored == null ? item.Quantity : Math.Max(0, item.Quantity - bought.GetValueOrDefault(item.Id));
        var held = stored == null
            ? plugin.Observations.StockOf(item.ItemId, item.Hq, plugin.Settings.Buying.StockOptions).Total
            : game.Count(item.ItemId, item.Hq) + stored.GetValueOrDefault((item.ItemId, item.Hq));
        return (int)Math.Clamp(item.Quantity - held, 0, int.MaxValue);
    }

    /// <param name="spending">The step is about to spend: compare the settings in full, not only when they moved.</param>
    /// <param name="travelling">The step moves between zones: the zone may differ, and the character is not there while a zone loads.</param>
    private void Guard(bool travelling = false, bool spending = false)
    {
        if (plugin.AutoRetainer.BlocksManualRuns) throw new InvalidOperationException("AutoRetainer integration was enabled during the run.");
        var current = plugin.CurrentCharacter?.ContentId;
        if ((!(travelling && current == null) && current != character) || settingsGuard.Changed(spending) || !plugin.Settings.Buying.Enabled)
            throw new InvalidOperationException("Character or buying settings changed. Approve the run again.");
        if (!travelling && Plugin.ClientState.TerritoryType != territory)
            throw new InvalidOperationException("The zone changed during the run. Approve the run again.");
    }

    /// <param name="totals">The most of each currency that the player approved for this run, as the window showed it.</param>
    public void Start(IReadOnlyDictionary<uint, uint> totals)
    {
        if (Running || plugin.RunActive || plugin.Halt.IsHalted) return;
        try
        {
            if (plugin.AutoRetainer.BlocksManualRuns) throw new InvalidOperationException("Disable AutoRetainer integration before buying.");
            if (plugin.Buying.CleanupPending || travel.CleanupError != null)
                throw new InvalidOperationException("Retry travel cleanup before starting another run.");
            var settings = plugin.Settings.Buying;
            if (plugin.CurrentCharacter == null || !settings.Enabled) throw new InvalidOperationException("Log in and enable Buying first.");
            if (totals.Count == 0 || totals.Values.All(v => v == 0)) throw new InvalidOperationException("Nothing was approved.");
            if (game.QuestionOpen) throw new InvalidOperationException("A question window is open. Answer it first.");

            var entries = BuyEntries.CurrencyShop(settings);
            bought.Clear(); Receipt.Clear(); EndedEarly = false;
            // Saddlebag and retainer stock are last readings: fix them now and never read them again in the run (D-089).
            baseline = entries.Where(i => i.KeepInStock).GroupBy(i => (i.ItemId, i.Hq)).ToDictionary(g => g.Key,
                g => plugin.Observations.StoredStockOf(g.Key.ItemId, g.Key.Hq, settings.StockOptions));
            var legs = new Dictionary<Guid, Leg>();
            var plan = Plan(baseline, legs);
            var stops = plan.Stops.Where(s => s.Planned > 0).ToList();
            foreach (var skipped in plan.Stops.Where(s => s.Planned == 0))
                plugin.Decisions.Record("Currency run", "Not bought", skipped.Skip ?? "Nothing is planned.", skipped.Request.Name);
            if (stops.Count == 0) throw new InvalidOperationException("No currency-shop entry can be bought now. The Buy List says why for each one.");

            character = plugin.CurrentCharacter.Value.ContentId; settingsGuard.Begin();
            territory = Plugin.ClientState.TerritoryType;
            approved = totals.ToDictionary(t => t.Key, t => t.Value);
            ledger = new(approved);
            oneAtATime = false; unverified = null;
            game.Reset();

            var steps = new List<RunStep>();
            // One visit for each shop of each NPC: get near, talk, pick the shop, exchange, close. This zone first.
            var start = territory;
            foreach (var group in stops.GroupBy(s => (s.Request.NpcId, s.Request.Entry.ShopId))
                         .OrderBy(g => g.First().Request.Territory == start ? 0 : 1).ThenBy(g => g.First().Request.Territory))
            {
                var first = group.First().Request;
                var npcId = first.NpcId; var npcName = first.NpcName; var shopName = first.Entry.ShopName;
                var leg = legs[first.EntryId];
                Vector3? spot = leg.Spot;
                // Teleport and aethernet when the NPC is far (D-129). In reach already, this step ends at once.
                steps.Add(new($"Travel to {npcName} ({first.Zone})", () =>
                {
                    Guard(true);
                    var result = travel.ReachPlace(leg.Route, leg.Territory, leg.Spot, npcName);
                    if (result == StepResult.Done) territory = leg.Territory;
                    return result;
                }, TimeSpan.FromMinutes(4)));
                steps.Add(new("Go to " + npcName, () =>
                { Guard(); return travel.OpenNpc(npcId, npcName, spot, () => game.MenuOpen || game.ShopOpen); }, TimeSpan.FromMinutes(4)));
                var selected = false;
                steps.Add(new("Open " + shopName, () =>
                {
                    Guard();
                    // An NPC with one shop may open it without a menu; the rows are checked by item id either way.
                    if (game.ShopOpen) return StepResult.Done;
                    if (!selected && game.MenuOpen) selected = game.SelectShop(shopName);
                    return StepResult.Wait;
                }, TimeSpan.FromSeconds(20)));
                foreach (var stop in group) AddExchangeStep(steps, entries.First(e => e.Id == stop.Request.EntryId), stop.Request);
                steps.Add(new("Close the shop", () =>
                {
                    Guard();
                    if (game.QuestionOpen) throw new InvalidOperationException("A question is still open. Answer it yourself; nothing was confirmed.");
                    return game.Close() && !Plugin.Condition[ConditionFlag.OccupiedInEvent] ? StepResult.Done : StepResult.Wait;
                }, TimeSpan.FromSeconds(20)));
            }
            plugin.Decisions.Record("Currency run", "Approved", "This run may spend at most " +
                string.Join(", ", approved.Select(a => $"{a.Value:N0} {plugin.CurrencyShops.CurrencyName(a.Key)}")) + ". Planned: " +
                string.Join("; ", stops.Select(s => $"{s.Planned:N0} x {s.Request.Name} at {s.Request.NpcName} ({s.Request.Zone})" +
                    (s.Request.Route.Length > 0 ? " [" + s.Request.Route + "]" : ""))) + ".");
            runner.Start(steps); wasRunning = true;
        }
        catch (Exception ex)
        {
            travel.Stop();
            plugin.Decisions.Record("Currency run", "Not started", ex.Message);
            Plugin.ChatGui.PrintError(ex.Message, "AutoTataru", null);
        }
    }

    private enum Stage { Select, Question, Declined, Verify }

    private void AddExchangeStep(List<RunStep> steps, BuyItem item, CurrencyRequest request)
    {
        var cost = request.Costs![0];
        var unitCost = cost.Amount;
        var currency = plugin.CurrencyShops.CurrencyName(cost.ItemId);
        var stage = Stage.Select;
        var quantity = 0; var rowIndex = -1;
        long beforeItem = 0, beforeCurrency = 0;
        var changedAt = DateTimeOffset.UtcNow; // when the stage last changed, for the waits below
        var scrolls = 0; var sets = 0;
        string? failure = null; // set when the question was refused and the run must halt after "No"
        DateTimeOffset? settleSince = null;

        void Enter(Stage next) { stage = next; changedAt = DateTimeOffset.UtcNow; }

        steps.Add(new($"Exchange for {item.Name}", () =>
        {
            Guard();
            var now = DateTimeOffset.UtcNow;
            if (game.InventoryBusy()) return StepResult.Wait;
            switch (stage)
            {
                case Stage.Verify:
                {
                    var itemNow = game.Count(item.ItemId, item.Hq);
                    var currencyNow = plugin.CurrencyShops.Held(cost.ItemId);
                    var total = (long)unitCost * quantity;
                    if (itemNow == beforeItem + quantity && currencyNow == beforeCurrency - total)
                    {
                        bought[item.Id] = bought.GetValueOrDefault(item.Id) + quantity;
                        unverified = null;
                        Receipt.Add(item.Name, item.Hq, quantity, (ulong)total, currency, item.KeepInStock);
                        plugin.Decisions.Record("Currency run", "Exchanged", $"{quantity:N0} for {total:N0} {currency} at {request.NpcName}. " +
                            $"Verified: you now have {itemNow:N0} in your bags and hold {currencyNow:N0} {currency}. " +
                            $"Approved total left: {ledger!.Left(cost.ItemId):N0}.", item.Name);
                        Enter(Stage.Select);
                        return StepResult.Wait;
                    }
                    if (now - changedAt > TimeSpan.FromSeconds(15))
                        throw new TimeoutException($"The exchange for {quantity:N0} {item.Name} was confirmed but not verified: the bags show " +
                            $"{itemNow - beforeItem:+#;-#;0} and {currency} shows {currencyNow - beforeCurrency:+#;-#;0}. " +
                            "Check your inventory before you start again; nothing is retried.");
                    return StepResult.Wait;
                }
                case Stage.Declined:
                    // "No" was sent: wait for the question to go, then halt or go on with one at a time.
                    if (game.QuestionOpen)
                    {
                        if (now - changedAt > TimeSpan.FromSeconds(10))
                            throw new InvalidOperationException("The question did not close after \"No\". Close it yourself; nothing was confirmed.");
                        return StepResult.Wait;
                    }
                    if (failure != null) throw new InvalidOperationException(failure);
                    Enter(Stage.Select);
                    return StepResult.Wait;
                case Stage.Question:
                {
                    if (game.Question() is not { } question)
                    {
                        if (now - changedAt > TimeSpan.FromSeconds(8))
                            throw new InvalidOperationException("The exchange question never appeared after the row was selected. Nothing was confirmed.");
                        return StepResult.Wait;
                    }
                    var total = (ulong)unitCost * (ulong)quantity;
                    var verdict = ExchangeQuestion.Check(question.ItemId, question.Quantity, question.Text, item.ItemId, quantity, total);
                    if (verdict != null)
                    {
                        // The quantity field did not take the number: go on with one for each exchange (user decision, D-128).
                        var fallBack = verdict.QuantityOnly && quantity > 1 && !oneAtATime;
                        if (!game.Answer(question.No, $"Decline: {verdict.Problem}")) return StepResult.Wait;
                        if (fallBack)
                        {
                            oneAtATime = true; sets = 0;
                            plugin.Decisions.Record("Currency run", "One at a time", $"{verdict.Problem}: \"{question.Text}\". I answered " +
                                "\"No\". The quantity field does not take a number from me, so the rest of this run exchanges one at a time.", item.Name);
                        }
                        else failure = $"{verdict.Problem}: \"{question.Text}\". I answered \"No\"; nothing was confirmed.";
                        Enter(Stage.Declined);
                        return StepResult.Wait;
                    }
                    var costs = new[] { new CurrencyAmount(cost.ItemId, (uint)total) };
                    if (!ledger!.Fits(costs))
                    {
                        if (!game.Answer(question.No, "Decline: over the approved total")) return StepResult.Wait;
                        failure = $"The exchange would pass the {currency} total you approved. I answered \"No\".";
                        Enter(Stage.Declined);
                        return StepResult.Wait;
                    }
                    if (!game.Answer(question.Yes, $"Confirm exchange: {question.Text}", () =>
                        {
                            Guard(spending: true);
                            // Reserved before the click and never handed back, so a doubtful exchange is not spent twice.
                            ledger.Reserve(costs);
                            beforeItem = game.Count(item.ItemId, item.Hq);
                            beforeCurrency = plugin.CurrencyShops.Held(cost.ItemId);
                            unverified = (item.Name, quantity, $"{total:N0} {currency}");
                        })) return StepResult.Wait;
                    Enter(Stage.Verify);
                    return StepResult.Wait;
                }
                default:
                {
                    if (game.QuestionOpen)
                        throw new InvalidOperationException("A question opened that I did not ask for. Answer it yourself; nothing was confirmed.");
                    if (!game.ShopOpen) throw new InvalidOperationException("The shop window closed during the run.");
                    var left = UnitsWanted(item, baseline);
                    if (left <= 0)
                    {
                        plugin.Decisions.Record("Currency run", "Entry done", $"Nothing more is wanted; {bought.GetValueOrDefault(item.Id):N0} bought in this run.", item.Name);
                        return StepResult.Done;
                    }
                    var rows = game.Rows(out var shown);
                    var (row, problem) = ExchangeWindow.Find(rows, item.ItemId, unitCost);
                    if (row == null) throw new InvalidOperationException($"{item.Name}: {problem} Nothing was selected.");
                    rowIndex = row.Index;
                    // The window and the game's own counter must agree on what is held before anything is selected.
                    var held = plugin.CurrencyShops.Held(cost.ItemId);
                    if (shown != held)
                    {
                        settleSince ??= now;
                        if (now - settleSince > TimeSpan.FromSeconds(5))
                            throw new InvalidOperationException($"The shop window shows {shown:N0} {currency} but the game counts {held:N0}. " +
                                "This may be a shop for another currency. Nothing was selected.");
                        return StepResult.Wait;
                    }
                    settleSince = null;
                    if (game.Row(rowIndex) is not { } state)
                    {
                        if (scrolls >= 5) throw new InvalidOperationException($"The row for {item.Name} did not come into view. Nothing was selected.");
                        if (game.ScrollTo(rowIndex)) scrolls++;
                        return StepResult.Wait;
                    }
                    var next = ExchangeBatch.Next(left, row.Max, state.Max, ledger!.Left(cost.ItemId), unitCost, held, oneAtATime);
                    if (next == 0)
                    {
                        plugin.Decisions.Record("Currency run", "Entry stopped", $"{left:N0} more wanted, but " +
                            (held < unitCost ? $"you hold {held:N0} {currency} and one costs {unitCost:N0}."
                                : $"the approved total has {ledger.Left(cost.ItemId):N0} {currency} left and one costs {unitCost:N0}.") +
                            $" {bought.GetValueOrDefault(item.Id):N0} bought in this run.", item.Name);
                        return StepResult.Done;
                    }
                    quantity = next;
                    // The row keeps the quantity of the exchange before (D-127), so the field is set even for one.
                    var taken = state.Quantity == quantity && state.Price == (ulong)unitCost * (ulong)quantity;
                    if (!taken)
                    {
                        // Give the window a moment to follow a number that was just set, then set it (again).
                        if (sets > 0 && now - changedAt < TimeSpan.FromMilliseconds(700)) return StepResult.Wait;
                        if (sets >= 2)
                        {
                            if (quantity > 1 && !oneAtATime)
                            {
                                oneAtATime = true; sets = 0;
                                plugin.Decisions.Record("Currency run", "One at a time", $"The row shows quantity {state.Quantity:N0} at " +
                                    $"{(state.Price is { } p ? p.ToString("N0") : "no price")} after I set {quantity:N0}. The quantity field does not " +
                                    "take a number from me, so the rest of this run exchanges one at a time.", item.Name);
                                return StepResult.Wait;
                            }
                            throw new InvalidOperationException($"The row for {item.Name} shows quantity {state.Quantity:N0} at " +
                                $"{(state.Price is { } q ? q.ToString("N0") : "no price")}, not {quantity:N0}. Nothing was selected.");
                        }
                        if (game.SetQuantity(rowIndex, quantity)) { sets++; changedAt = now; }
                        return StepResult.Wait;
                    }
                    if (!game.ClickRow(rowIndex, $"{quantity:N0} {item.Name}")) return StepResult.Wait;
                    sets = 0; scrolls = 0;
                    Enter(Stage.Question);
                    return StepResult.Wait;
                }
            }
        // Long, because the fallback exchanges one at a time; every wait inside has its own, short limit.
        }, TimeSpan.FromMinutes(30)));
    }

    public void Update()
    {
        runner.Tick();
        if (!Running) Finish();
    }

    /// <summary>Tidies up once after a run has ended, whoever ended it, and says what is in doubt and what was bought.</summary>
    private void Finish()
    {
        if (!wasRunning) return;
        wasRunning = false;
        EndedEarly = runner.Status != "Complete";
        travel.Stop();
        // Stopping between "Yes" and the check leaves an exchange whose outcome is not known. Say so plainly (D-085).
        if (unverified is { } doubt)
        {
            plugin.Decisions.Record("Currency run", "Unverified exchange", $"{doubt.Quantity:N0} for {doubt.Cost} was confirmed but never " +
                "checked against your bags and currency. It may or may not have gone through; check before you start again. Nothing is retried.",
                doubt.Item);
            Plugin.ChatGui.PrintError($"Stopped just after exchanging for {doubt.Quantity:N0} {doubt.Item} ({doubt.Cost}). " +
                "Check your bags and currency: that exchange was never verified.", "AutoTataru", null);
            unverified = null;
        }
        if (EndedEarly && Receipt.AfterEarlyStop() is { } exchanged)
        {
            plugin.Decisions.Record("Currency run", "Bought before the stop", exchanged);
            Plugin.ChatGui.Print(exchanged, "AutoTataru", null);
        }
    }

    /// <summary>Ends a run from outside, such as an unload, with the same warnings as any other end (D-130).</summary>
    public void Stop()
    {
        runner.Stop("Stopped; check the last exchange before you start again");
        Finish();
        travel.Stop();
    }
}
