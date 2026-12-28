using MarketPilot.Core.Config;
using MarketPilot.Core.Game;
using MarketPilot.Core.Pricing;
using MarketPilot.Core.Services.Universalis;

namespace MarketPilot.Core.Tasks;

public sealed record StockSlot(int Container, int Slot, uint ItemId, bool Hq, int Quantity);
public sealed record SellAction(SellItem Item, bool Hq, int Container, int SourceSlot, int MarketSlot,
    int Quantity, uint Price, uint PreviousPrice, int SourceQuantity, string Reason)
{
    public bool Reprice => PreviousPrice != 0;
}

public static class SellingPlan
{
    /// <summary>Home-world data, fetched and uploaded recently. Data-centre scans never price a listing (M15).</summary>
    public static bool Fresh(MarketSnapshot market, string homeWorld, DateTimeOffset now) =>
        !string.IsNullOrEmpty(homeWorld) && market.World == homeWorld &&
        market.FetchedAt >= now.AddMinutes(-5) && market.FetchedAt <= now.AddMinutes(1) &&
        market.Data.LastUploadTime >= now.AddMinutes(-30).ToUnixTimeMilliseconds() &&
        market.Data.LastUploadTime <= now.AddMinutes(1).ToUnixTimeMilliseconds();

    public static SellItem? Match(IEnumerable<SellItem> entries, uint id, bool hq) =>
        entries.FirstOrDefault(i => i.ItemId == id && i.Quality == (hq ? ItemQuality.HqOnly : ItemQuality.NqOnly)) ??
        entries.FirstOrDefault(i => i.ItemId == id && i.Quality == ItemQuality.Any);

    /// <param name="only">
    /// The one item and quality to plan for, or null for every entry (D-121). A sell run compares and then lists one
    /// item at a time, so its quote is seconds old when it is used. Every other item and quality is passed over: no
    /// skip, no log line, nothing added to <paramref name="skipped"/>. The reserve, the listing limit and own-listing
    /// protection still read the whole Sell List and every retainer's listings.
    /// </param>
    public static SellAction? Next(IReadOnlyList<SellItem> entries, SellingSettings settings,
        IReadOnlyList<StockSlot> stock, IReadOnlyList<RetainerListing> current, IReadOnlyList<RetainerListing> all,
        IReadOnlyDictionary<(uint, bool), MarketSnapshot> markets, string homeWorld, IReadOnlySet<string> ownNames,
        DateTimeOffset now, ISet<(uint, bool)> skipped, Action<string, string> log,
        IReadOnlyDictionary<(uint, bool), LiveMarketQuote>? liveQuotes = null, bool allowReprice = true,
        ISet<(uint, bool)>? repriceNotes = null, ISet<(uint, bool)>? listingNotes = null,
        (uint ItemId, bool Hq)? only = null, Func<uint, uint>? vendorSellPrice = null)
    {
        foreach (var item in entries.OrderBy(i => i.Priority).ThenBy(i => i.ItemName, StringComparer.OrdinalIgnoreCase))
        foreach (var hq in new[] { false, true })
        {
            if (only is { } one && (item.ItemId, hq) != one) continue;
            if (Match(entries, item.ItemId, hq) != item || skipped.Contains((item.ItemId, hq))) continue;
            // Nothing can be listed or repriced for a quality this retainer neither holds nor lists: skip quietly.
            if (!stock.Any(s => s.ItemId == item.ItemId && s.Hq == hq) && !current.Any(l => l.ItemId == item.ItemId && l.Hq == hq))
            { skipped.Add((item.ItemId, hq)); continue; }
            void Skip(string reason) { if (skipped.Add((item.ItemId, hq))) log(item.ItemName, reason); }
            // Only a live comparison can work a floor out (D-122): without one, a typed minimum is still required.
            if (item.SkipReason(liveQuotes != null && settings.AutomaticMinPrice) is { } invalid) { Skip(invalid); continue; }
            if (item.Temporary) { Skip("Temporary entries await verified sale attribution; skipped."); continue; }
            markets.TryGetValue((item.ItemId, hq), out var market);
            LivePriceResult result;
            if (liveQuotes != null)
            {
                if (!liveQuotes.TryGetValue((item.ItemId, hq), out var quote))
                { Skip("No live comparison for this item/quality."); continue; }
                result = LiveSellingPrice.Calculate(item, settings, hq, quote, market, homeWorld, now,
                    vendorSellPrice?.Invoke(item.ItemId) ?? 0);
            }
            else
            {
                if (market == null || !Fresh(market, homeWorld, now))
                { Skip("Missing or stale market data (maximum upload age: 30 minutes)."); continue; }
                if (settings.DontUndercutOwnListings && market.Data.Listings?.Any(l => l.Hq == hq &&
                        string.IsNullOrWhiteSpace(l.RetainerName)) == true)
                { Skip("A market listing has no retainer name; cannot safely exclude own listings."); continue; }
                var filtered = market with { Data = market.Data with { Listings = market.Data.Listings?
                    .Where(l => !settings.DontUndercutOwnListings || !ownNames.Contains(l.RetainerName ?? "")).ToArray() } };
                var legacy = PricingEngine.Calculate(item, settings, hq, filtered, new HashSet<string>());
                result = new(legacy.Price, legacy.Reason, 1, 999_999_999);
            }
            if (result.Price is not { } price || price > 999_999_999)
            { Skip(result.Reason); continue; }
            // A listing we keep is a decision too: say why once per item/quality, so "it did not undercut" is answerable
            // from the log instead of the saved files. Every kept listing is gathered into that one line, grouped by
            // reason, so seven listings already at the floor read as one sentence rather than silence.
            var kept = new List<(uint Price, string Why)>();
            foreach (var listing in current.Where(l => allowReprice && l.ItemId == item.ItemId && l.Hq == hq))
            {
                var reprice = ProtectOwn(price, all.Where(l => l.RetainerId != listing.RetainerId || l.Slot != listing.Slot));
                if (reprice > result.High)
                { kept.Add(((uint)listing.UnitPrice, $"the target {reprice:N0} is above the credible range (up to {result.High:N0})")); continue; }
                if (item.MaxPrice is { } max && reprice > max)
                { kept.Add(((uint)listing.UnitPrice, $"the target {reprice:N0} is above the maximum price {max:N0}")); continue; }
                if (listing.UnitPrice == reprice)
                { kept.Add(((uint)listing.UnitPrice, "already at the target price")); continue; }
                var change = Math.Abs((decimal)reprice - listing.UnitPrice) * 100 / listing.UnitPrice;
                if (change <= settings.RepriceThresholdPercent)
                { kept.Add(((uint)listing.UnitPrice, $"{reprice:N0} is {change:0.##}% away, at or under the {settings.RepriceThresholdPercent:0.##}% reprice threshold")); continue; }
                if (now - listing.FirstSeen < TimeSpan.FromMinutes(settings.MinMinutesBetweenReprices))
                { kept.Add(((uint)listing.UnitPrice, $"{reprice:N0} is due, but this listing was priced {(now - listing.FirstSeen).TotalMinutes:N0} minutes ago and the reprice interval is {settings.MinMinutesBetweenReprices} minutes")); continue; }
                return new(item, hq, 0, (int)listing.Slot, (int)listing.Slot, listing.Quantity, reprice,
                    (uint)listing.UnitPrice, 0, result.Reason);
            }
            if (kept.Count > 0 && repriceNotes != null && repriceNotes.Add((item.ItemId, hq)))
                log(item.ItemName, string.Join(" ", kept.GroupBy(k => (k.Price, k.Why)).Select(g =>
                    $"Kept {g.Key.Price:N0}{(g.Count() > 1 ? $" ({g.Count()} listings)" : "")}: {g.Key.Why}.")) +
                    $" Pricing: {result.Reason}");
            // Why no new stack goes up, once per item/quality per run: the last silent case in the planner.
            void Hold(string reason) { if (listingNotes != null && listingNotes.Add((item.ItemId, hq))) log(item.ItemName, reason); }
            price = ProtectOwn(price, all);
            if (price > result.High) { Skip("Own-listing protection exceeds the credible history range."); continue; }
            if (item.MaxPrice is { } ceiling && price > ceiling) { Skip("Own-listing guard exceeds ceiling."); continue; }
            // Don't undercut our own listings while they are still the cheapest. Once a competitor ask is at or
            // below our lowest own price, follow the competitor (D-039: otherwise sibling listings pin repricing).
            uint ProtectOwn(uint target, IEnumerable<RetainerListing> other) => settings.DontUndercutOwnListings &&
                other.Where(l => l.ItemId == item.ItemId && l.Hq == hq).Select(l => (ulong?)l.UnitPrice).Min() is { } ownMinimum &&
                (result.LowestAsk is not { } competitor || ownMinimum < competitor)
                ? (uint)Math.Max(target, ownMinimum) : target;
            var count = all.Count(l => l.ItemId == item.ItemId &&
                (item.Quality == ItemQuality.Any || l.Hq == hq));
            if (count >= item.MaxListings)
            { Hold($"Not listing more: {count} of the {item.MaxListings} allowed listings are already up across your retainers."); continue; }
            if (current.Count >= 20) { Hold("Not listing more: this retainer's 20 market slots are full."); continue; }
            // Exact-quality overrides own their stock, even when disabled; never borrow their reserve.
            var held = stock.Where(s => Match(entries, s.ItemId, s.Hq) == item).Sum(s => (long)s.Quantity);
            var available = held - item.Reserve;
            var source = stock.FirstOrDefault(s => s.ItemId == item.ItemId && s.Hq == hq);
            if (source == null) { Hold($"Nothing new to list: none in this retainer's bags ({(hq ? "HQ" : "NQ")})."); continue; }
            if (available <= 0)
            { Hold($"Not listing more: holding {held:N0}, all kept back by the reserve of {item.Reserve:N0}."); continue; }
            var quantity = (int)Math.Min(Math.Min(available, item.ListingStackSize), source.Quantity);
            var slot = Enumerable.Range(0, 20).First(n => current.All(l => l.Slot != n));
            return new(item, hq, source.Container, source.Slot, slot, quantity, price, 0, source.Quantity, result.Reason);
        }
        return null;
    }
}
