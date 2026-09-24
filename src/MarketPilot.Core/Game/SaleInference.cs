namespace MarketPilot.Core.Game;

/// <summary>Actual rates received from the game, keyed by verified native retainer town. No guessed defaults.</summary>
public sealed record MarketTaxSnapshot(string World, DateTimeOffset ReceivedAt, DateTimeOffset ValidUntil,
    Dictionary<byte, uint> Rates)
{
    public uint? Rate(string world, byte town, DateTimeOffset from, DateTimeOffset to) =>
        world == World && ReceivedAt <= from && to < ValidUntil && Rates.TryGetValue(town, out var rate) && rate <= 100
            ? rate : null;
}

public sealed record SaleInferenceResult(SaleRecord[] Sales, string? Unreconciled = null);

/// <summary>Conservative snapshot reconciliation. It never authorizes a selling action.</summary>
public static class SaleInference
{
    public static SaleInferenceResult Compare(RetainerRecord? previous, RetainerSnapshot current, uint gil,
        byte town, MarketTaxSnapshot? taxes)
    {
        if (previous?.ListingsObservedAt is not { } from || previous.ListingsGil is not { } oldGil ||
            previous.CharacterId != current.CharacterId || previous.RetainerId != current.RetainerId ||
            current.CapturedAt <= from) return new([]);

        // Match identical listings as a multiset, ignoring slot moves/compaction. Then discard price/quantity
        // changes to surviving item/quality pairs: a replacement is ambiguous, never evidence of a sale.
        var remaining = current.Listings.ToList();
        var missing = new List<RetainerListing>();
        foreach (var old in previous.Listings)
        {
            var index = remaining.FindIndex(l => l.ItemId == old.ItemId && l.Hq == old.Hq &&
                l.Quantity == old.Quantity && l.UnitPrice == old.UnitPrice);
            if (index >= 0) remaining.RemoveAt(index); else missing.Add(old);
        }
        var vanished = new List<RetainerListing>();
        foreach (var old in missing)
        {
            // Several old stacks and a changed survivor cannot be assigned to each other reliably.
            // Keep the whole item/quality group out rather than choose an arbitrary old asking price.
            if (remaining.Any(l => l.ItemId == old.ItemId && l.Hq == old.Hq))
            {
                if (gil != oldGil && missing.Count(l => l.ItemId == old.ItemId && l.Hq == old.Hq) > 1)
                    return new([], "Ambiguous replaced/repriced stacks and changed gil; no inferred sales recorded.");
            }
            else if (!(previous.InferenceExcludedSlots ?? []).Contains(old.Slot)) vanished.Add(old);
        }
        if (vanished.Count == 0 || gil == oldGil) return new([]);
        var increase = (long)gil - oldGil;
        SaleInferenceResult Unreconciled(string why) => new([], $"{vanished.Count} vanished listings; gil change {increase:N0}: {why}");
        if (increase < 0) return Unreconciled("withdrawal or another gil change; no inferred sales recorded.");
        if (previous.ListingTown != town || taxes?.Rate(current.World, town, from, current.CapturedAt) is not { } tax)
            return Unreconciled("town changed or verified tax rate unavailable/expired; view market tax rates at a retainer vocate.");
        if (vanished.Any(l => l.Quantity <= 0 || l.UnitPrice is 0 or > 999_999_999 || l.Quantity > 99))
            return Unreconciled("invalid saved listing values.");

        // Tax is rounded down per whole listing, not per unit. Decimal avoids multiplication overflow.
        var nets = vanished.Select(l => (long)(l.Quantity * (decimal)l.UnitPrice -
            decimal.Floor(l.Quantity * (decimal)l.UnitPrice * tax / 100))).ToArray();
        var expected = nets.Sum();
        if (expected <= 0 || increase < expected)
            return Unreconciled($"expected {expected:N0} net gil at {tax}% tax; partial proceeds or withdrawal.");
        return new(vanished.Select((l, i) => new SaleRecord(Guid.NewGuid(), current.CharacterId, current.World,
            l.ItemId, l.Name, l.Hq, l.Quantity, nets[i], current.CapturedAt, SaleSource.Inferred,
            current.RetainerId, current.Retainer, from, current.CapturedAt, l.UnitPrice, l.Slot)).ToArray());
    }
}
