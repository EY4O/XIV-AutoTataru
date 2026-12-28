using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MarketPilot.Core.Config;
using MarketPilot.Core.Import;
using MarketPilot.Game;

namespace MarketPilot.Tasks;

/// <summary>
/// "Set limits" for a Buy List group (D-088): asks Universalis for recent data-centre sales of each entry still missing a
/// ceiling or budget and fills only the missing values. It never switches an entry on and never overwrites a limit
/// the user set. Prices are fetched in the background; settings are only written on the game thread.
/// </summary>
public sealed class ImportLimitFiller(Plugin plugin) : IDisposable
{
    private sealed record Found(Guid EntryId, string Name, LimitSuggestion? Suggestion, string Reason);

    private readonly CancellationTokenSource lifetime = new();
    private Task<List<Found>>? pending;
    private string groupName = "";

    public bool Running => pending is { IsCompleted: false };
    public string Status { get; private set; } = "";

    public void Start(BuyGroup group)
    {
        if (Running || plugin.RunActive) return;
        var settings = plugin.Settings.Buying;
        // Automatic entries have their limits worked out when needed (D-094); only own-limit entries need filling in.
        var entries = settings.Items.Where(i => i.GroupId == group.Id && i.Source == BuySource.Market && i.Limits == LimitMode.Manual &&
                                                (i.MaxUnitPrice == 0 || i.MaxSpend == 0))
            .Select(i => (i.Id, i.ItemId, i.Hq, i.Quantity, i.Name)).ToArray();
        groupName = group.Name;
        if (entries.Length == 0)
        {
            Status = "Nothing to fill in: every entry has both limits or uses automatic limits.";
            return;
        }
        var margin = settings.ImportMarginPercent;
        var dataCentre = Worlds.DataCentre; // read here: the fetch runs off the game thread
        if (dataCentre.Length == 0) { Status = "Log in first: limits come from your data centre's sales."; return; }
        Status = $"Asking Universalis about {entries.Length} entr{(entries.Length == 1 ? "y" : "ies")}…";
        plugin.Decisions.Record("BuyGroup", "Limits requested",
            $"Group \"{group.Name}\": recent {dataCentre} sales for {entries.Length} entries without limits, +{margin}%.");
        pending = Task.Run(async () =>
        {
            var found = new List<Found>();
            foreach (var e in entries)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                try
                {
                    var market = await plugin.PricingCommand
                        .GetMarketAsync(e.ItemId, e.Hq, ImportLimits.SampleSize, lifetime.Token, dataCentre).ConfigureAwait(false);
                    var suggestion = ImportLimits.Suggest(market, e.Hq, e.Quantity, margin, out var reason);
                    found.Add(new(e.Id, e.Name, suggestion, reason));
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                catch (Exception ex) { found.Add(new(e.Id, e.Name, null, "Universalis request failed: " + ex.Message)); }
            }
            return found;
        }, lifetime.Token);
    }

    /// <summary>Applies finished results on the game thread, where settings may be changed.</summary>
    public void Update()
    {
        if (pending is not { IsCompleted: true } done) return;
        pending = null;
        if (!done.IsCompletedSuccessfully) { Status = "Setting limits failed or was cancelled."; return; }
        if (plugin.RunActive)
        {
            Status = "A run started before prices arrived; nothing was changed. Try again when it ends.";
            return;
        }
        var settings = plugin.Settings.Buying;
        int filled = 0, skipped = 0;
        foreach (var result in done.Result)
        {
            var entry = settings.Items.FirstOrDefault(i => i.Id == result.EntryId);
            if (entry == null) continue;
            if (result.Suggestion is not { } s)
            {
                skipped++;
                plugin.Decisions.Record("BuyGroup", "Limits not set", result.Reason, result.Name);
                continue;
            }
            // Only the missing values: a limit the user typed is theirs.
            if (entry.MaxUnitPrice == 0) entry.MaxUnitPrice = s.Ceiling;
            if (entry.MaxSpend == 0) entry.MaxSpend = s.Budget;
            filled++;
            plugin.Decisions.Record("BuyGroup", "Limits set", s.Reason + " Still switched off until you enable it.", result.Name);
        }
        if (filled > 0) plugin.MarkDirty();
        Status = $"\"{groupName}\": limits set for {filled}, {skipped} left for you to set. Review, then switch entries on.";
    }

    public void Dispose() { lifetime.Cancel(); lifetime.Dispose(); }
}
