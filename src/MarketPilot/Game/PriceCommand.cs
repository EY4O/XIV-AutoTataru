using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Text.SeStringHandling;
using MarketPilot.Core.Config;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Game;

/// <summary>Snapshots config on the game thread; polls completion there so HTTP never touches game services.</summary>
public sealed class PriceCommand(Plugin plugin) : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly CancellationTokenSource lifetime = new();
    private UniversalisClient? client;
    private Task<Outcome>? pending;
    private sealed record Outcome(string Item, string Decision, string Reason, PricingResult? Pricing = null,
        uint ItemId = 0, bool Hq = false, string? ChatSummary = null);

    /// <param name="scope">
    /// The home world's name for selling, or the data centre's for buying (D-074, M15). Read it on the game thread
    /// (<see cref="Worlds"/>) and pass it in: this may be awaited from a background task.
    /// </param>
    public Task<MarketSnapshot> GetMarketAsync(uint itemId, bool hq, int historyCount, CancellationToken token,
        string scope) => Client.GetAsync(itemId, hq, historyCount, scope, token);

    /// <summary>
    /// One client for every caller, game thread or background: its gate is what keeps requests to one a second, and two
    /// clients created by a race would each keep their own (pre-launch audit, D-108).
    /// </summary>
    private UniversalisClient Client => LazyInitializer.EnsureInitialized(ref client,
        () => new UniversalisClient(http, userAgent: $"AutoTataru/{Plugin.PluginInterface.Manifest.AssemblyVersion}"));

    public void Start(string[] args)
    {
        if (args.Length is < 2 or > 3 || !uint.TryParse(args[1], out var itemId) || itemId == 0 ||
            (args.Length == 3 && !args[2].Equals("hq", StringComparison.OrdinalIgnoreCase)))
        {
            Report(new("", "Skipped", "Usage: /taru price <itemId> [hq]"));
            return;
        }
        Start(itemId, args.Length == 3);
    }

    public void Start(uint itemId, bool hq, bool scan = false)
    {
        if (pending != null)
        {
            Report(new("", "Skipped", "A price request is already running."));
            return;
        }
        if (plugin.Halt.IsHalted)
        {
            Report(new("", "Skipped", "HALTED. Use /taru resume first."));
            return;
        }
        var info = plugin.Items.Get(itemId);
        if (info == null || !info.IsMarketable || (hq && !info.CanBeHq))
        {
            Report(new(itemId.ToString(), "Skipped", "Unknown, unmarketable, or invalid HQ item."));
            return;
        }
        var quality = hq ? ItemQuality.HqOnly : ItemQuality.NqOnly;
        var entries = plugin.Settings.EffectiveSellList(plugin.CurrentCharacter?.ContentId ?? 0);
        var entry = entries.FirstOrDefault(i => i.ItemId == itemId && i.Quality == quality) ??
                    entries.FirstOrDefault(i => i.ItemId == itemId && i.Quality == ItemQuality.Any);
        var item = entry?.Clone();
        if (scan && entry != null) plugin.Floors.Enqueue(entry, hq);
        var automatic = plugin.Settings.Selling.AutomaticMinPrice;
        if (!scan && (item == null || item.SkipReason(automatic) is not null))
        {
            Report(new(info.Name, "Skipped", item?.SkipReason(automatic) ?? (automatic
                ? "Add this quality to the Sell List first."
                : "Add this quality to the sell list and set a min price first.")));
            return;
        }
        // An unlisted scan has no typed floor: observed prices remain available, and a suggestion is given only when
        // the automatic minimum is on (D-122).
        item ??= SellItem.CreateDefault(info.Id, info.Name, hq, info.StackSize);
        var source = plugin.Settings.Selling;
        var settings = new SellingSettings
        {
            DefaultStrategy = source.DefaultStrategy,
            DefaultUndercut = source.DefaultUndercut.Clone(),
            HistorySampleSize = source.HistorySampleSize,
            DontUndercutOwnListings = source.DontUndercutOwnListings,
            AutomaticMinPrice = automatic,
        };
        var home = Worlds.HomeName;
        if (home.Length == 0)
        {
            Report(new(info.Name, "Skipped", "Log in first: prices are checked for your home world."));
            return;
        }
        pending = FetchAsync(item, settings, hq, home, plugin.Halt.Token, scan);
        if (!scan) Plugin.ChatGui.Print($"Checking {info.Name} ({(hq ? "HQ" : "NQ")}) on {home}…", "AutoTataru", null);
    }

    private async Task<Outcome> FetchAsync(SellItem item, SellingSettings settings, bool hq, string home,
        CancellationToken halt, bool scan)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, halt);
        cancellation.CancelAfter(TimeSpan.FromSeconds(45));
        var label = $"{item.ItemName} ({(hq ? "HQ" : "NQ")})";
        try
        {
            var market = await Client.GetAsync(item.ItemId, hq, settings.HistorySampleSize, home,
                cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            var result = PricingEngine.Calculate(item, settings, hq, market);
            var upload = market.Data.LastUploadTime == 0 ? "never" :
                DateTimeOffset.FromUnixTimeMilliseconds(market.Data.LastUploadTime).ToString("u");
            var summary = scan ? MarketScan.From(market.Data, hq) + " " : "";
            var reason = scan && result.Price == null ? "Selling suggestion skipped: " + result.Reason : result.Reason;
            return new(label, result.Price is { } price ? $"Suggested {price} gil/unit" : scan ? "Scanned" : "Skipped",
                $"{home}; upload {upload}; fetched {market.FetchedAt:u}. {summary}{reason}", result,
                item.ItemId, hq, scan ? MarketScan.From(market.Data, hq).ChatSummary(market.World) : null);
        }
        catch (OperationCanceledException)
        {
            return new(label, "Cancelled", "Price request halted, timed out, or plugin unloaded.");
        }
        catch (Exception ex)
        {
            return new(label, "Failed", $"Universalis pricing failed: {ex.Message}");
        }
    }

    public void Update()
    {
        if (pending is not { IsCompleted: true }) return;
        var outcome = pending.GetAwaiter().GetResult();
        pending = null;
        if (plugin.Halt.IsHalted && outcome.Pricing != null)
            outcome = new(outcome.Item, "Cancelled", "Price request halted before result delivery.");
        Report(outcome);
    }

    private void Report(Outcome outcome)
    {
        plugin.Decisions.Record("Price", outcome.Decision, outcome.Reason, outcome.Item, pricing: outcome.Pricing);
        if (outcome.ChatSummary != null)
        {
            var message = new SeStringBuilder().AddText("Price: Scanned ")
                .AddItemLink(outcome.ItemId, outcome.Hq).AddText(outcome.ChatSummary).Build();
            Plugin.ChatGui.Print(message, "AutoTataru", null);
            return;
        }
        Plugin.ChatGui.Print($"{outcome.Item}: {outcome.Decision}. {outcome.Reason}", "AutoTataru", null);
    }

    public void Dispose()
    {
        lifetime.Cancel();
        http.Dispose();
        lifetime.Dispose();
    }
}
