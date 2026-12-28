using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MarketPilot.Core.Config;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Game;

public sealed class FloorPrefill(Plugin plugin, PriceCommand pricing) : IDisposable
{
    /// <param name="Home">The home world when queued: the floor is priced there (M15).</param>
    private sealed record Request(SellItem Item, bool Hq, ulong Character, int Revision, string Home);
    private readonly Queue<Request> queue = new();
    private Request? active;
    private Task<MarketSnapshot>? pending;
    private CancellationTokenSource? cancellation;

    public void Enqueue(SellItem item, bool hq)
    {
        // With the automatic minimum on (D-122) the run works the floor out; nothing is fetched or written here.
        if (plugin.Settings.Selling.AutomaticMinPrice) return;
        if (item.MinPrice != null || item.Quality == ItemQuality.Any || plugin.Halt.IsHalted ||
            plugin.CurrentCharacter is not { } character || Worlds.HomeName is not { Length: > 0 } home ||
            queue.Count >= 32 || active?.Item == item || queue.Any(r => r.Item == item)) return;
        queue.Enqueue(new(item, hq, character.ContentId, item.MinPriceRevision, home));
    }

    private bool StillCurrent(Request request) => !plugin.Halt.IsHalted && !plugin.Settings.Selling.AutomaticMinPrice &&
        plugin.CurrentCharacter?.ContentId == request.Character && request.Item.MinPrice == null &&
        request.Item.MinPriceRevision == request.Revision &&
        request.Item.Quality == (request.Hq ? ItemQuality.HqOnly : ItemQuality.NqOnly) &&
        (plugin.Settings.GlobalSellList.Contains(request.Item) ||
         (plugin.Settings.Characters.TryGetValue(request.Character, out var profile) && profile.SellList.Contains(request.Item)));

    private void Apply(Request request, MarketSnapshot market)
    {
        if (!StillCurrent(request)) return;
        var (item, hq) = (request.Item, request.Hq);
        var suggestion = FloorSuggestion.Calculate(item.ItemId, hq, market, request.Home, DateTimeOffset.UtcNow);
        if (suggestion.Price is { } price && (item.MaxPrice == null || price <= item.MaxPrice))
        {
            item.MinPrice = price;
            plugin.MarkDirty();
            plugin.Decisions.Record("Floor", $"Prefilled {price:N0} gil/unit", suggestion.Reason, item.ItemName);
        }
        else plugin.Decisions.Record("Floor", "Left unset", suggestion.Price != null ? "Suggested floor exceeds your ceiling." : suggestion.Reason, item.ItemName);
    }

    public void Update()
    {
        if (active != null && !StillCurrent(active)) cancellation?.Cancel();
        // Writing a minimum changes the Sell List, which would trip an active run's settings guard: apply when idle.
        if (pending is { IsCompleted: true } && plugin.RunActive) return;
        if (pending is { IsCompleted: true })
        {
            try { Apply(active!, pending.GetAwaiter().GetResult()); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { plugin.Decisions.Record("Floor", "Left unset", ex.Message, active?.Item.ItemName); }
            pending = null; active = null; cancellation?.Dispose(); cancellation = null;
        }
        if (pending != null) return;
        while (queue.TryDequeue(out var request))
        {
            if (!StillCurrent(request)) continue;
            active = request;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(plugin.Halt.Token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(45));
            pending = pricing.GetMarketAsync(request.Item.ItemId, request.Hq, 20, cancellation.Token, request.Home);
            break;
        }
    }

    public void Dispose()
    {
        queue.Clear(); cancellation?.Cancel();
        var source = cancellation;
        if (pending != null) _ = pending.ContinueWith(t => { _ = t.Exception; source?.Dispose(); }, TaskScheduler.Default);
        else source?.Dispose();
    }
}
