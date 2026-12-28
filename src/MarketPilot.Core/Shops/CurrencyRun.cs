using MarketPilot.Core.Tasks;

namespace MarketPilot.Core.Shops;

/// <summary>One currency-shop entry that a run may buy (M20c, D-128), with everything the plan needs to judge it.</summary>
/// <param name="UnitsWanted">Units still wanted when the plan was made.</param>
/// <param name="Costs">The cost of one exchange, or null when it could not be worked out.</param>
/// <param name="Blocked">Why the run cannot buy this entry at all, or null.</param>
/// <param name="Territory">The zone of the NPC.</param>
/// <param name="Route">How the run gets there from another zone, in words for the approval; empty when it only walks.</param>
public sealed record CurrencyRequest(Guid EntryId, string Name, uint ItemId, bool Hq, int UnitsWanted, ShopEntry Entry,
    IReadOnlyList<CurrencyAmount>? Costs, uint NpcId, string NpcName, string Zone, string? Blocked, uint Territory = 0,
    string Route = "");

/// <param name="Wanted">Exchanges that cover every unit wanted.</param>
/// <param name="Planned">Exchanges that the held currencies cover, after the entries before this one took their part.</param>
/// <param name="Skip">Why nothing is planned, or null.</param>
public sealed record CurrencyStop(CurrencyRequest Request, int Wanted, int Planned, string? Skip);

/// <summary>
/// What a currency run would do now. <see cref="Totals"/> is what the player approves: the most the run may spend of
/// each currency. The run can spend less, never more.
/// </summary>
public sealed record CurrencyRunPlan(IReadOnlyList<CurrencyStop> Stops, IReadOnlyDictionary<uint, uint> Totals)
{
    public static readonly CurrencyRunPlan Empty = new([], new Dictionary<uint, uint>());
    public bool Buys => Stops.Any(s => s.Planned > 0);
}

public static class CurrencyRunPlanner
{
    /// <summary>
    /// Exchanges whose windows were not recorded (D-127) and that a run must therefore leave alone: more than one cost,
    /// more than one unit or a second item for one exchange, and an HQ item. The recordings show one cost, one NQ unit.
    /// </summary>
    public static string? NotRecorded(ShopEntry entry, IReadOnlyList<CurrencyAmount> costs) =>
        costs.Count != 1 ? "This exchange asks for more than one kind of payment. That window was not recorded yet, so I do not buy it."
        : entry.ReceiveCount != 1 ? "One exchange gives more than one unit. That was not recorded yet, so I do not buy it."
        : entry.AlsoGives != 0 ? "One exchange gives a second item. That was not recorded yet, so I do not buy it."
        : entry.Hq ? "This exchange gives an HQ item. That was not recorded yet, so I do not buy it."
        : null;

    /// <summary>
    /// Shares the held currencies between the entries, in list order. An entry that comes later gets what the entries
    /// before it left.
    /// </summary>
    public static CurrencyRunPlan Plan(IEnumerable<CurrencyRequest> requests, Func<uint, long> held)
    {
        var left = new Dictionary<uint, long>();
        var totals = new Dictionary<uint, uint>();
        var stops = new List<CurrencyStop>();
        foreach (var request in requests)
        {
            if (request.Blocked != null) { stops.Add(new(request, 0, 0, request.Blocked)); continue; }
            if (request.Costs is not { Count: > 0 } costs) { stops.Add(new(request, 0, 0, "The cost could not be worked out.")); continue; }
            if (request.UnitsWanted <= 0) { stops.Add(new(request, 0, 0, "Nothing is needed.")); continue; }
            var receive = Math.Max(1u, request.Entry.ReceiveCount);
            var wanted = (int)Math.Min(int.MaxValue, ((long)request.UnitsWanted + receive - 1) / receive);
            long planned = wanted;
            foreach (var cost in costs)
            {
                if (!left.TryGetValue(cost.ItemId, out var have)) left[cost.ItemId] = have = Math.Max(0, held(cost.ItemId));
                planned = Math.Min(planned, cost.Amount == 0 ? 0 : have / cost.Amount);
            }
            if (planned <= 0) { stops.Add(new(request, wanted, 0, "You do not hold enough for one exchange.")); continue; }
            foreach (var cost in costs)
            {
                var spend = cost.Amount * planned;
                left[cost.ItemId] -= spend;
                totals[cost.ItemId] = (uint)Math.Min(uint.MaxValue, totals.GetValueOrDefault(cost.ItemId) + spend);
            }
            stops.Add(new(request, wanted, (int)planned, null));
        }
        return new(stops, totals);
    }
}

/// <summary>One row of the exchange window, as its values give it.</summary>
/// <param name="Max">The most that one exchange can give, as the window states it.</param>
public sealed record ExchangeRow(int Index, uint ItemId, uint Cost, uint Owned, uint Max);

/// <summary>
/// The values of the ShopExchangeCurrency window, at the places the recordings of 2026-11-28 showed (D-127). Every
/// block holds one value for each row and the blocks are 122 values apart. Nothing here is taken from memory.
/// </summary>
public static class ExchangeWindow
{
    public const int Count = 3, CountAgain = 4, Held = 86, Block = 122;
    public const int Cost = 456, Owned = 700, ItemId = 1066, Max = 1188, RowNumber = 1310;

    /// <summary>Values that the window must have for the last block to be readable.</summary>
    public const int ValuesNeeded = RowNumber + Block;

    /// <summary>
    /// Reads the rows, or says why the window is not the one that was recorded. The window repeats each row's own
    /// number in its last block; a window that does not is laid out differently, and nothing is read from it.
    /// </summary>
    /// <param name="value">An unsigned value of the window by index, or null when that value is missing or of another type.</param>
    public static (IReadOnlyList<ExchangeRow>? Rows, string? Problem) Read(Func<int, uint?> value)
    {
        if (value(Count) is not { } count || value(CountAgain) != count)
            return (null, "The shop window does not state its row count where the recorded window did.");
        if (count is 0 or > Block) return (null, $"The shop window states {count} rows; between 1 and {Block} were expected.");
        var rows = new List<ExchangeRow>((int)count);
        for (var row = 0; row < count; row++)
        {
            if (value(RowNumber + row) != (uint)row)
                return (null, $"Row {row} of the shop window does not carry its own number; the layout differs from the recorded window.");
            if (value(ItemId + row) is not { } item || item == 0 || value(Cost + row) is not { } cost ||
                value(Owned + row) is not { } owned || value(Max + row) is not { } max)
                return (null, $"Row {row} of the shop window is missing a value that the recorded window had.");
            rows.Add(new(row, item, cost, owned, max));
        }
        return (rows, null);
    }

    /// <summary>The one row that gives this item at the cost the game data states, or why there is none.</summary>
    public static (ExchangeRow? Row, string? Problem) Find(IReadOnlyList<ExchangeRow> rows, uint itemId, uint unitCost)
    {
        var matches = rows.Where(r => r.ItemId == itemId).ToList();
        if (matches.Count == 0) return (null, "The item is not in the shop window that opened.");
        if (matches.Count > 1) return (null, "The shop window lists the item more than once; I cannot tell the rows apart.");
        return matches[0].Cost == unitCost ? (matches[0], null)
            : (null, $"The shop window asks {matches[0].Cost:N0} for one; the game data says {unitCost:N0}.");
    }
}

/// <summary>The exchange question (SelectYesno), checked before "Yes" (D-127, D-128).</summary>
public static class ExchangeQuestion
{
    /// <summary>Value places seen in both recordings: the item id and the quantity are numbers, whatever the client language.</summary>
    public const int Text = 0, Yes = 1, No = 2, ItemId = 14, Quantity = 19, ValuesNeeded = 20;

    /// <param name="QuantityOnly">The item and the total would be right for the quantity the question states: only the quantity field did not take.</param>
    public sealed record Verdict(string Problem, bool QuantityOnly);

    /// <summary>Why the question must be answered "No", or null when it states exactly this exchange.</summary>
    /// <param name="total">The cost of all <paramref name="quantity"/> exchanges together.</param>
    public static Verdict? Check(uint? itemValue, int? quantityValue, string question, uint itemId, int quantity, ulong total)
    {
        if (itemValue != itemId)
            return new($"The question is about item {(itemValue is { } other ? "#" + other : "(none)")}, not #{itemId}", false);
        var numbers = PurchaseConfirmation.Numbers(question);
        if (quantityValue != quantity)
        {
            // The same exchange at another quantity: the unit cost times that quantity is what the text must then state.
            var unit = quantity > 0 ? total / (ulong)quantity : 0;
            var consistent = quantityValue is > 0 and var stated && numbers.Contains(unit * (ulong)stated);
            return new($"The question states quantity {(quantityValue?.ToString() ?? "(none)")}, not {quantity}", consistent);
        }
        if (!numbers.Contains(total))
            return new($"The question does not state the expected cost of {total:N0}", false);
        return null;
    }
}

public static class ExchangeBatch
{
    /// <summary>
    /// How many exchanges to ask for in one question: never more than are wanted, than the window and its quantity
    /// field allow, than the approved total still covers or than the player can pay for now. 0 means stop.
    /// </summary>
    public static int Next(int exchangesLeft, uint windowMax, int inputMax, ulong approvedLeft, uint unitCost, long heldNow,
        bool oneAtATime)
    {
        if (exchangesLeft <= 0 || unitCost == 0) return 0;
        long most = Math.Min(exchangesLeft, Math.Min((long)windowMax, inputMax));
        most = Math.Min(most, (long)Math.Min(approvedLeft / unitCost, int.MaxValue));
        most = Math.Min(most, Math.Max(0, heldNow) / unitCost);
        if (most <= 0) return 0;
        return oneAtATime ? 1 : (int)most;
    }
}
