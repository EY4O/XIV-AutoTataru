using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MarketPilot.Core.Services.Universalis;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Tasks;
using MarketPilot.Game;

namespace MarketPilot.Tasks;

public sealed class SellRun : IDisposable
{
    private readonly Plugin plugin;
    private readonly PriceCommand pricing;
    private readonly SellingGame game;
    private readonly TaskRunner runner;
    private readonly LiveSellingMarket comparison;
    private readonly Dictionary<(uint, bool), LiveMarketQuote> liveQuotes = [];
    private readonly Dictionary<(uint, bool), MarketSnapshot> markets = [];
    private readonly HashSet<(uint, bool)> skipped = [];
    private readonly HashSet<(uint, bool)> repriceNotes = [];
    private readonly HashSet<(uint, bool)> listingNotes = [];
    private CancellationTokenSource? cancellation;
    private Task<MarketSnapshot>? fetch;
    private ulong character;
    private string home = ""; // the home world, where every price is taken (M15)
    private ulong retainer;
    private string? retainerName;
    private string config = "";
    private SellAction? action;
    private DateTimeOffset actionAt;
    private int operations;
    public bool Running => runner.Running;
    public string Status => runner.Status;

    public SellRun(Plugin plugin, PriceCommand pricing)
    {
        this.plugin = plugin; this.pricing = pricing; game = new(plugin); runner = new(plugin.Halt);
        comparison = new(plugin);
        runner.Changed += status => plugin.Decisions.Record("Sell run", status, "Single-retainer run; no automatic retry of submitted actions.",
            retainer: retainerName);
    }

    private string Config() => JsonSerializer.Serialize(new { plugin.Settings.Selling, plugin.Settings.ActionIntervalMilliseconds,
        Entries = plugin.Settings.EffectiveSellList(character) });

    public void Start(bool fromAutoRetainer = false)
    {
        if (Running || plugin.Buying.Running || plugin.Halt.IsHalted) return;
        try
        {
            if (plugin.Buying.CleanupPending) throw new InvalidOperationException("Resolve travel cleanup before selling.");
            if (!fromAutoRetainer && plugin.AutoRetainer.BlocksManualRuns)
                throw new InvalidOperationException("AutoRetainer integration owns scheduling. Disable it for manual runs.");
            if (!plugin.Settings.Selling.SellingEnabled) throw new InvalidOperationException("Enable Selling in Settings first.");
            if (plugin.Settings.Selling.Validate().Count != 0) throw new InvalidOperationException("Fix invalid Selling settings first.");
            var state = game.Read();
            if (20 - state.Current.Length < plugin.Settings.Selling.MinFreeSlots) throw new InvalidOperationException("Retainer does not meet minimum free slots.");
            character = plugin.CurrentCharacter!.Value.ContentId; retainer = state.RetainerId; retainerName = state.Name; config = Config();
            home = Worlds.HomeName; // game.Read() has just confirmed the player is there
            markets.Clear(); liveQuotes.Clear(); comparison.Reset(); skipped.Clear(); repriceNotes.Clear(); listingNotes.Clear(); action = null; operations = 0; settlingSince = null; listingStage = 0;
            cancellation?.Dispose(); cancellation = CancellationTokenSource.CreateLinkedTokenSource(plugin.Halt.Token);
            var steps = new List<RunStep>();
            foreach (var entry in plugin.Settings.EffectiveSellList(character).Where(i => i.SkipReason() == null && !i.Temporary))
            foreach (var hq in new[] { false, true })
            {
                if (SellingPlan.Match(plugin.Settings.EffectiveSellList(character), entry.ItemId, hq) != entry) continue;
                var id = entry.ItemId; var quality = hq;
                if (!state.Stock.Any(s => s.ItemId == id && s.Hq == quality) &&
                    !state.Current.Any(l => l.ItemId == id && l.Hq == quality)) continue;
                var comparing = false;
                steps.Add(new($"Compare {entry.ItemName} ({(hq ? "HQ" : "NQ")}) and history", () =>
                {
                    Guard();
                    if (!comparing)
                    {
                        var current = game.Read();
                        if (current.RetainerId != retainer) throw new InvalidOperationException("Active retainer changed.");
                        comparison.Begin(id, quality, current); comparing = true;
                    }
                    if (comparison.Poll() is not { } quote) return StepResult.Wait;
                    liveQuotes[(id, quality)] = quote;
                    // Display only (D-044): the Retainers tab's Market badge uses the newest in-game comparison.
                    plugin.Observations.Roster.UpdateQuote(new(id, quality, LiveSellingPrice.LowestCompetingAsk(quote, quality), quote.CapturedAt));
                    return StepResult.Done;
                }, TimeSpan.FromSeconds(60)));
                steps.Add(new($"History fallback: {entry.ItemName} ({(hq ? "HQ" : "NQ")})", () =>
                {
                    Guard();
                    fetch ??= FetchHistory(id, quality, cancellation.Token);
                    if (!fetch.IsCompleted) return StepResult.Wait;
                    try { markets[(id, quality)] = fetch.GetAwaiter().GetResult(); }
                    catch (Exception ex) when (!cancellation.IsCancellationRequested)
                    { plugin.Decisions.Record("History", "Universalis unavailable", ex.Message, entry.ItemName); }
                    finally { fetch = null; }
                    return StepResult.Done;
                }, TimeSpan.FromSeconds(45)));
            }
            steps.Add(new("List/reprice and verify", PollActions, TimeSpan.FromMinutes(10)));
            runner.Start(steps);
        }
        catch (Exception ex) { plugin.Decisions.Record("Sell run", "Not started", ex.Message); Plugin.ChatGui.PrintError(ex.Message, "AutoTataru", null); }
    }

    private void Guard()
    {
        plugin.AutoRetainer.GuardSale();
        if (plugin.CurrentCharacter?.ContentId != character || !plugin.Settings.Selling.SellingEnabled || Config() != config)
            throw new InvalidOperationException("Character or selling configuration changed. Restart explicitly.");
    }

    private async Task<MarketSnapshot> FetchHistory(uint id, bool quality, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await pricing.GetMarketAsync(id, quality, plugin.Settings.Selling.HistorySampleSize, timeout.Token, home)
            .ConfigureAwait(false);
    }

    private DateTimeOffset? settlingSince;
    private string? settlingReason;

    // 0 idle, 1 dialog opening, 2 values set/verifying, 3 confirm clicked (awaiting native state).
    private int listingStage;
    public bool ChangingListing => Running && action != null;
    private bool valuesSet;
    private int[] slotsBefore = [];

    private void Stamp(ulong retainerId, int slot, SellAction done)
    {
        var stamps = plugin.Configuration.ListingStamps;
        var now = DateTimeOffset.UtcNow;
        foreach (var old in stamps.Where(p => now - p.Value.At > TimeSpan.FromDays(14)).Select(p => p.Key).ToArray()) stamps.Remove(old);
        stamps[$"{retainerId}:{slot}"] = new() { ItemId = done.Item.ItemId, Hq = done.Hq, Quantity = done.Quantity, Price = done.Price, At = now };
        plugin.MarkDirty();
    }

    private StepResult PollActions()
    {
        Guard();
        if (action != null && listingStage is 1 or 2)
        {
            if (DateTimeOffset.UtcNow - actionAt > TimeSpan.FromSeconds(15))
                throw new TimeoutException("Price window did not become ready. Close it; nothing was confirmed.");
            if (listingStage == 1)
            {
                if (game.FillListingDialog(action, ref valuesSet) != true) return StepResult.Wait;
                listingStage = 2;
            }
            if (!game.ConfirmListingDialog(action)) return StepResult.Wait;
            listingStage = 3; actionAt = DateTimeOffset.UtcNow; operations++;
            plugin.Decisions.Record(action.Reprice ? "Reprice" : "List", "Submitted", (action.Reprice ? $"{action.PreviousPrice:N0} -> " : "") +
                $"{action.Quantity} units at {action.Price:N0} gil/unit via the game's price window. {action.Reason}", action.Item.ItemName, retainerName);
            return StepResult.Wait;
        }
        if (action != null && DateTimeOffset.UtcNow - actionAt > TimeSpan.FromSeconds(15))
            throw new TimeoutException("Listing confirmation timed out. Inspect retainer; the submitted action will not be retried.");
        if (game.InventoryBusy() || SellingGame.Visible("RetainerSell")) return StepResult.Wait;
        SellingState state;
        // 18:59 live log: 130 ms after a listing, slots and MarketItemCount briefly disagreed. Wait, bounded.
        try { state = game.Read(); settlingSince = null; }
        catch (ListingsSettlingException ex) when ((settlingSince ??= DateTimeOffset.UtcNow) > DateTimeOffset.UtcNow.AddSeconds(-15))
        {
            if (settlingReason != ex.Message) { settlingReason = ex.Message; plugin.Decisions.Record("Sell", "Waiting", ex.Message); }
            return StepResult.Wait;
        }
        if (state.RetainerId != retainer) throw new InvalidOperationException("Active retainer changed.");
        if (action != null)
        {
            bool confirmed;
            if (action.Reprice)
                // Same slot, same item and quantity, new price; no other listing may appear.
                confirmed = state.Current.Length == slotsBefore.Length && state.Current.Any(l => l.Slot == action.MarketSlot &&
                    l.ItemId == action.Item.ItemId && l.Hq == action.Hq && l.Quantity == action.Quantity && l.UnitPrice == action.Price);
            else
            {
                // The game chooses the market slot; require a newly occupied slot with the exact item, quantity and price.
                confirmed = state.Current.Any(l => !slotsBefore.Contains((int)l.Slot) && l.ItemId == action.Item.ItemId &&
                    l.Hq == action.Hq && l.Quantity == action.Quantity && l.UnitPrice == action.Price);
                var remaining = state.Stock.FirstOrDefault(s => s.Container == action.Container && s.Slot == action.SourceSlot);
                confirmed &= (remaining?.Quantity ?? 0) == action.SourceQuantity - action.Quantity &&
                    (remaining == null || remaining.ItemId == action.Item.ItemId && remaining.Hq == action.Hq);
            }
            if (!confirmed) return StepResult.Wait;
            var placed = state.Current.First(l => (action.Reprice ? l.Slot == action.MarketSlot : !slotsBefore.Contains((int)l.Slot)) &&
                l.ItemId == action.Item.ItemId && l.Hq == action.Hq && l.Quantity == action.Quantity && l.UnitPrice == action.Price);
            Stamp(state.RetainerId, (int)placed.Slot, action);
            plugin.Decisions.Record(action.Reprice ? "Reprice" : "List", "Observed complete",
                $"{action.Quantity} units at {action.Price:N0} gil/unit; {(action.Reprice ? "same market slot repriced" : "inventory and new market slot")} verified.",
                action.Item.ItemName, state.Name);
            action = null; listingStage = 0;
            return StepResult.Wait;
        }
        if (operations >= 100) throw new InvalidOperationException("Run operation limit reached.");
        var next = SellingPlan.Next(plugin.Settings.EffectiveSellList(character), plugin.Settings.Selling, state.Stock,
            state.Current, state.All, markets, home, state.OwnNames, DateTimeOffset.UtcNow, skipped,
            (item, reason) => plugin.Decisions.Record("Sell", "Skipped", reason, item, state.Name), liveQuotes,
            repriceNotes: repriceNotes, listingNotes: listingNotes);
        if (next == null) return StepResult.Done;
        if (!game.OpenListingDialog(next, state)) return StepResult.Wait;
        if (next.Reprice) plugin.Observations.Roster.ExcludeFromInference(character, retainer, (uint)next.MarketSlot);
        action = next; listingStage = 1; valuesSet = false; actionAt = DateTimeOffset.UtcNow;
        slotsBefore = state.Current.Select(l => (int)l.Slot).ToArray();
        return StepResult.Wait;
    }

    public void Update()
    {
        runner.Tick();
        if (!Running) CancelFetch();
    }
    private void CancelFetch()
    {
        comparison.Reset();
        cancellation?.Cancel();
        if (fetch != null) { _ = fetch.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default); fetch = null; }
    }
    public void Stop() { runner.Stop("Stopped; inspect last listing before restarting"); CancelFetch(); }
    public void Dispose() { Stop(); comparison.Dispose(); cancellation?.Dispose(); }
}
