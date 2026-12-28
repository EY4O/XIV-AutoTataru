using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using MarketPilot.Core.Config;
using MarketPilot.Core.Tasks;
using MarketPilot.Core.Vendors;
using MarketPilot.Game;

namespace MarketPilot.Tasks;

/// <summary>
/// Asks Universalis where each Buy List entry is cheapest across the data centre (D-074). Read-only: it fetches
/// prices, nothing else. It never travels, buys or changes a setting, and the live board still decides every purchase.
/// </summary>
public sealed class ShoppingScanner(Plugin plugin) : IDisposable
{
    /// <param name="Age">How stale Universalis says its own data is.</param>
    /// <param name="Vendor">An NPC cheaper than the market (D-091); the item leaves the route for the player to buy there.</param>
    /// <param name="Listed">Where this item is listed, and the cheapest stack within limits per world (D-098, D-100).</param>
    /// <param name="Full">The same scan without the run budget, for what finishing the list costs (D-119).</param>
    /// <param name="Basis">What the limits in <paramref name="Listed"/> were worked out from (D-130).</param>
    public sealed record Row(BuyItem Item, ItemScan Scan, string BestWorld, string ThisWorld, TimeSpan Age,
        VendorPick? Vendor = null, WorldListings? Listed = null, ItemScan? Full = null, ScanBasis? Basis = null);

    /// <summary>
    /// Per item and quality, where it was listed at the last scan and the cheapest stack within limits per world, or
    /// null when there is no scan young enough to trust (the route's own 20-minute lifetime). A run uses it to avoid
    /// searching, or travelling for, what cannot be bought there (D-098, D-100). An entry whose data centre, margin, NPC
    /// price, limit mode or typed ceiling has changed since the scan is left out, and so is searched for (D-130).
    /// </summary>
    public IReadOnlyDictionary<(uint, bool), WorldListings>? FreshListings(IEnumerable<(BuyItem Item, ScanBasis Basis)> wanted)
    {
        if (!Offer.Fresh) return null;
        var rows = Results.Where(r => r.Listed != null).GroupBy(r => (r.Item.ItemId, r.Item.Hq)).ToDictionary(g => g.Key, g => g.First());
        return wanted.Where(w => rows.TryGetValue((w.Item.ItemId, w.Item.Hq), out var row) && row.Basis == w.Basis)
            .ToDictionary(w => (w.Item.ItemId, w.Item.Hq), w => rows[(w.Item.ItemId, w.Item.Hq)].Listed!);
    }

    private readonly CancellationTokenSource lifetime = new();
    private Task? pending;

    public bool Running => pending is { IsCompleted: false };

    /// <summary>A scan has been asked for at least once, so the UI should show its status even when it found nothing.</summary>
    public bool Attempted { get; private set; }
    public string Status { get; private set; } = "Not scanned yet.";
    public IReadOnlyList<Row> Results { get; private set; } = [];

    /// <summary>How old the scan is, and whether its route may still be approved (D-130).</summary>
    public RouteOffer Offer { get; } = new(limitsNow: () => Limits(plugin));

    private static (long Revision, DateTimeOffset At, RouteLimits Value)? limitsCache;

    /// <summary>
    /// Today's price limits. The window asks on every frame, so they are read again only after a settings change, and
    /// twice a second besides, in case an edit did not announce itself.
    /// </summary>
    private static RouteLimits Limits(Plugin plugin)
    {
        var now = DateTimeOffset.UtcNow;
        if (limitsCache is { } c && c.Revision == plugin.SettingsRevision && now - c.At < TimeSpan.FromMilliseconds(500)) return c.Value;
        var value = RouteLimits.Of(plugin.Settings.Buying);
        limitsCache = (plugin.SettingsRevision, now, value);
        return value;
    }
    public DateTimeOffset? ScannedAt => Offer.ScannedAt;

    /// <summary>The route these prices suggest. A proposal only: the user approves it before anything moves.</summary>
    public ShoppingRoute? Route { get; private set; }

    /// <summary>What finishing the list on <see cref="Route"/> costs, with the run budget set aside (D-119).</summary>
    public ShoppingTally? Tally { get; private set; }

    /// <summary>
    /// The run budget offered for approval with <see cref="Route"/>: the tally plus the headroom, under the saved limit
    /// (M18e, D-123). Read with today's settings, so a limit changed after the scan still holds it down.
    /// </summary>
    public uint? Proposal => ShopApproval.Propose(Tally, plugin.Settings.Buying.MaxSpendPerRun,
        plugin.Settings.Buying.BudgetHeadroomPercent);

    public bool RouteUsable => Route is { Stops.Count: > 0 } && Offer.Usable;

    public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }

    public void Start()
    {
        if (Running) return;
        Attempted = true;
        // Entries shared between groups are scanned once, combined as a run would buy them (D-086).
        var merged = BuyEntries.Merge(plugin.Settings.Buying);
        foreach (var m in merged.Where(m => m.Conflict != null))
            plugin.Decisions.Record("Buy", "Scan skipped", m.Conflict!, m.Item.Name);
        var items = merged.Where(m => m.Conflict == null).Select(m => m.Item).ToArray();
        if (items.Length == 0)
        {
            // A currency-shop entry has no price to scan (D-125): say where it is bought, so Shop does not look broken.
            var currency = BuyEntries.CurrencyShop(plugin.Settings.Buying).Count > 0;
            Status = currency ? "No market-board entry to scan. Currency-shop entries use the approval in Currency shops."
                : "No enabled entries to scan.";
            plugin.Decisions.Record("Buy", "Scan skipped", currency
                ? "No market-board entry is switched on. Currency-shop entries have no price to scan; the Currency shops block has their approval."
                : "No enabled Buy List entries.");
            return;
        }
        // Prices are compared against the world the player is on, across the data centre they are on (M15): the home world
        // only when they are standing on it.
        var home = (int)Travel.CurrentWorld;
        var scope = Worlds.DataCentre;
        if (scope.Length == 0) { Status = "Log in to scan prices."; return; }
        Visiting = Worlds.Visiting;
        // The saved limit, or none: with none, each entry fills to its own limits, so the route already plans the whole
        // list and no second scan is needed once a budget is approved (M18e, D-123).
        var budget = ShopApproval.PlanningBudget(plugin.Settings.Buying.MaxSpendPerRun);
        // Wanted is read on this thread: the observed inventory is not safe to touch from a background task.
        var wanted = items.ToDictionary(i => i.Id, i => i.KeepInStock ? i.Quantity - (int)Held(i) : i.Quantity);
        // The NPC to compare against is chosen here too: teleport ranks read game state, which a background task must not.
        var here = (uint)Plugin.ClientState.TerritoryType;
        var ranks = new Dictionary<uint, long?>();
        var onMarket = plugin.Settings.Buying.VendorItemsOnMarket; // opted in: the board decides (D-095)
        var vendors = items.ToDictionary(i => i.Id, i => i.Hq || onMarket ? null : VendorChoice.Choose(
            plugin.Vendors.OffersFor(i.ItemId), here, Travel.Preferred,
            t => ranks.TryGetValue(t, out var r) ? r : ranks[t] = Travel.TeleportRank(t)));
        Status = $"Scanning {items.Length} item(s) across the data centre…";
        Results = [];
        Offer.Withdraw();
        Route = null;
        Tally = null;
        // The ticks are only shown, and only restrict a route, while "Only visit ticked worlds" is on (D-104, D-123). Only
        // this data centre's ticks count, and none while visiting another one (M15).
        var dataCentreWorlds = Worlds.DataCentreWorlds().Select(w => (int)w.RowId).ToHashSet();
        var allowed = plugin.Settings.Buying.CrossWorld && !Visiting
            ? plugin.Settings.Buying.Worlds.Select(w => (int)w).Where(dataCentreWorlds.Contains).ToHashSet() : [];
        var threshold = plugin.Settings.Buying.MinWorldSavingGil;
        plugin.Decisions.Record("Buy", "Scan started",
            $"Asking Universalis for {scope} prices on {items.Length} entr{(items.Length == 1 ? "y" : "ies")}. " +
            "Prices only: nothing travels or is bought.");
        var margin = plugin.Settings.Buying.ImportMarginPercent;
        var limits = RouteLimits.Of(plugin.Settings.Buying); // noted now: they may change while the scan runs
        pending = Task.Run(() => ScanAll(items, wanted, vendors, budget, home, scope, threshold, allowed, margin, limits), lifetime.Token);
    }

    /// <summary>The last scan ran on another data centre: its route is for reading, and only this world is bought on.</summary>
    public bool Visiting { get; private set; }

    private long Held(BuyItem item) =>
        plugin.Observations.StockOf(item.ItemId, item.Hq, plugin.Settings.Buying.StockOptions).Total;

    private async Task ScanAll(BuyItem[] items, Dictionary<Guid, int> wanted, Dictionary<Guid, VendorOffer?> vendors,
        uint budget, int home, string scope, uint minSaving, HashSet<int> allowed, int margin, RouteLimits limits)
    {
        var rows = new List<Row>();
        var failed = new List<string>();
        try
        {
            foreach (var item in items)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                // One item's failure must not sink the rest of the scan (A-001).
                try
                {
                    rows.Add(await ScanOne(item, wanted.GetValueOrDefault(item.Id), vendors.GetValueOrDefault(item.Id),
                        budget, home, scope, margin).ConfigureAwait(false));
                }
                catch (Exception ex) when (!lifetime.IsCancellationRequested) // a Universalis timeout is not a cancel
                {
                    failed.Add(item.Name);
                    plugin.Decisions.Record("Buy", "Scan failed", ex.Message + " Left out of this scan and its route.", item.Name);
                }
            }
            Results = rows;
            // Items an NPC sells for less are bought there by hand, so the market route leaves them out (D-091).
            Route = ShoppingRoutePlanner.Build(rows.Where(r => r.Vendor == null).Select(r => r.Scan).ToList(), home, minSaving, allowed);
            Tally = ShoppingTally.Build(Route, rows.Where(r => r.Vendor == null && r.Full != null).Select(r => r.Full!).ToList());
            Offer.Offer(limits);
            plugin.Decisions.Record("Buy", "Route proposed", Describe(Route));
            if (Tally.Needed > 0)
                plugin.Decisions.Record("Buy", "To finish the list", $"About {Tally.Needed:N0} gil on this route, with each " +
                    "entry's own limits and no run budget; " + (budget == uint.MaxValue
                        ? "no run limit is saved, so the budget is the figure you approve."
                        : $"your saved run limit is {budget:N0}.") +
                    (Tally.Short.Count > 0 ? $" Whole stacks within limits won't finish {string.Join(", ", Tally.Short)}." : ""));
            var advised = rows.Count(r => r.Vendor == null && r.Scan.Best != null && r.Scan.Best.WorldId != home);
            var fromNpcs = rows.Count(r => r.Vendor != null);
            Status = (advised == 0
                ? $"Scanned {rows.Count} item(s): none is cheaper elsewhere right now"
                : $"Scanned {rows.Count} item(s): {advised} cheaper on another world") +
                (fromNpcs > 0 ? $", {fromNpcs} cheaper from an NPC." : ".") +
                (failed.Count > 0 ? $" Could not scan {string.Join(", ", failed)}; see the Decision Log." : "");
            plugin.Decisions.Record("Buy", "Scan complete", Status);
        }
        catch (OperationCanceledException) { Status = "Scan cancelled."; }
        catch (Exception ex)
        {
            Status = "Scan failed: " + ex.Message;
            plugin.Decisions.Record("Buy", "Scan failed", ex.Message);
        }
    }

    private async Task<Row> ScanOne(BuyItem item, int wanted, VendorOffer? npc, uint budget, int home, string scope, int margin)
    {
        // Data-centre scope: per-listing worlds are what make this worth doing.
        var snapshot = await plugin.PricingCommand
            .GetMarketAsync(item.ItemId, item.Hq, 20, lifetime.Token, scope).ConfigureAwait(false);
        // Automatic limits come from this same snapshot, so the scan and its route use the numbers they show (D-094).
        var basis = new LimitBasis(scope, margin, npc?.Price);
        (uint, uint)? auto = null; string? autoReason = null;
        if (item.Limits == LimitMode.Auto)
        {
            var ceiling = AutoLimits.Ceiling(snapshot, item.Hq, margin, npc?.Price, DateTimeOffset.UtcNow, out var why);
            plugin.AutoLimitBook.Record(item.ItemId, item.Hq, ceiling, why, basis);
            autoReason = why;
            if (ceiling is { } c) auto = (c, AutoLimits.Budget(c, wanted));
            plugin.Decisions.Record("Buy", "Auto limits", why, item.Name);
        }
        var scan = ShoppingScan.Scan(item, wanted, snapshot, budget, home, auto, autoReason, npc?.Price);
        // Again with no run budget: the route's fills stop at it, so only this says what finishing costs (D-119).
        var full = ShoppingScan.Scan(item, wanted, snapshot, uint.MaxValue, home, auto, autoReason, npc?.Price);
        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, snapshot.Data.LastUploadTime));
        var vendor = VendorChoice.Decide(item, wanted, scan, npc);
        var stackCeiling = item.Limits == LimitMode.Auto
            ? auto is { } a ? AutoLimits.Capped(a.Item1, item.MaxUnitPrice) : 1u // no automatic limit: nothing within limits
            : item.MaxUnitPrice;
        var listed = WorldListings.From(snapshot.Data.Listings ?? [], item.Hq, stackCeiling, npc?.Price);
        var row = new Row(item, scan, WorldName(scan.Best?.WorldId), WorldName(home), age, vendor, listed, full,
            ScanBasis.Of(item, basis));
        plugin.Decisions.Record("Buy", "Scan", Describe(row, home), item.Name);
        if (vendor != null)
            plugin.Decisions.Record("Buy", "Cheaper from an NPC", vendor.Reason +
                " Left out of the route for you to buy from the NPC.", item.Name);
        return row;
    }

    public string Describe(ShoppingRoute route)
    {
        if (Visiting && route.Travels)
            return $"{route.Stops.Count(s => s.WorldId != route.HomeWorldId)} other world(s) would be cheaper, but you're " +
                "visiting another data centre: I only buy on this world until you're home. Use Buy here to shop on this world.";
        if (route.Note != null) return route.Note + Unticked(route);
        var stops = string.Join(" then ", route.Stops.Select(s =>
            $"{WorldName(s.WorldId)} ({string.Join(", ", s.Items.Select(i => $"{i.Offer.Units:N0} {i.Item.Name}"))})"));
        var notes = RouteNotes(route);
        return $"{stops}. About {route.EstimatedSpend:N0} gil, {route.SavingSummary()}.{(notes.Length > 0 ? " " + notes : "")} " +
            "Nothing moves until you approve it.";
    }

    /// <summary>The worlds the route leaves out and what that costs, for the route panel; empty when there is nothing to say.</summary>
    public string RouteNotes(ShoppingRoute route) => ((route.Skipped.Count == 0 ? "" :
        $"Skipped {string.Join(", ", route.Skipped.Select(s => $"{WorldName(s.WorldId)} (saves only {s.Saving:N0})"))}.") +
        Unticked(route)).Trim();

    public string NameOf(int worldId) => WorldName(worldId);

    /// <summary>Names what the ticked worlds cost, so a narrower search never passes for the cheapest (D-104).</summary>
    private static string Unticked(ShoppingRoute route)
    {
        if (route.Unticked is not { Count: > 0 } unticked) return "";
        var left = route.LeftOut ?? [];
        var cheaper = string.Join(", ", unticked.Select(u =>
            $"{u.Item} on {WorldName(u.CheapestWorldId)}{(left.Contains(u.Item) ? " (left out)" : "")}"));
        return $" Cheaper on unticked worlds: {cheaper}. Only the worlds ticked in Settings > Buying are visited; " +
            "tick none to allow the whole data centre.";
    }

    private static string Describe(Row row, int home)
    {
        if (row.Scan.Best is not { } best) return row.Scan.Note ?? "Nothing to advise.";
        var where = best.WorldId == home ? $"{row.BestWorld} (this world)" : row.BestWorld;
        var saving = row.Scan.Saving is { } gil and > 0 ? $", saving about {gil:N0} gil against here" : "";
        var fill = best.Units == row.Scan.Wanted ? $"{best.Units:N0} units"
            : $"{best.Units:N0} units ({row.Scan.Wanted:N0} wanted, whole stacks)";
        return $"Cheapest on {where}: {fill} for about {best.Total:N0} gil " +
            $"({best.UnitCost:N0}/unit including estimated tax){saving}. Universalis data {Age(row.Age)} old.";
    }

    private static string Age(TimeSpan age) => age < TimeSpan.Zero ? "of unknown age"
        : age.TotalMinutes < 90 ? $"{age.TotalMinutes:N0} minutes" : $"{age.TotalHours:N0} hours";

    private static string WorldName(int? id) => id is not > 0 ? "—"
        : Plugin.DataManager.GetExcelSheet<World>().GetRowOrDefault((uint)id.Value) is { } world
            ? world.Name.ExtractText() : "#" + id;
}
