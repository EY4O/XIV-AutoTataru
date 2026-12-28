namespace MarketPilot.Core.Config;

/// <summary>How an entry's gil/unit ceiling and budget are decided (M13, D-094).</summary>
public enum LimitMode
{
    /// <summary>The user's own values; 0 in a field means no limit of that kind (D-062).</summary>
    Manual,

    /// <summary>
    /// Worked out when needed from the median of recent sales on the data centre plus a margin, capped by a reachable NPC. Any value
    /// the user types still caps it.
    /// </summary>
    Auto,
}

/// <summary>Where a Buy List entry is bought (M20, D-125).</summary>
public enum BuySource
{
    /// <summary>The market board, for gil. Every entry saved before M20 loads as this.</summary>
    Market,

    /// <summary>An NPC's currency shop: tomestones, scrips, seals, tokens. Market scans and market runs leave it alone.</summary>
    CurrencyShop,
}

public sealed class BuyItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public BuySource Source { get; set; }

    /// <summary>
    /// For a currency-shop entry, the exchange the player chose: the SpecialShop row and the position inside it. An item
    /// can be had from several shops for different currencies, so the choice is the player's and is never guessed.
    /// </summary>
    public uint ShopId { get; set; }
    public int ShopEntry { get; set; }
    public uint ItemId { get; set; }
    public string Name { get; set; } = "";
    public bool Hq { get; set; }
    public bool Enabled { get; set; } = true;
    public int Quantity { get; set; } = 1;

    /// <summary>The <see cref="BuyGroup"/> this entry belongs to, or null when ungrouped (D-086).</summary>
    public Guid? GroupId { get; set; }

    /// <summary>Quantity is a stock level to keep, not a one-run amount: a run buys only the shortfall (D-062).</summary>
    public bool KeepInStock { get; set; }

    /// <summary>
    /// Accept a stack larger than the amount still wanted (D-065). Listings are whole stacks, so without this an
    /// entry short of a full stack can never be filled. Budgets, gil and bag space still bound what is bought.
    /// </summary>
    public bool AllowOvershoot { get; set; }

    /// <summary>
    /// How far past the amount still wanted a stack may go, as a percentage of it (D-072). 100 allows at most twice
    /// what is left, 0 allows none, and a large value is effectively unlimited. Only used with AllowOvershoot.
    /// </summary>
    public int MaxOvershootPercent { get; set; } = 100;

    /// <summary>Largest stack this entry may take when <paramref name="remaining"/> units are still wanted.</summary>
    public long OvershootLimit(int remaining) => !AllowOvershoot ? remaining
        : remaining + (long)remaining * Math.Clamp(MaxOvershootPercent, 0, 100_000) / 100;

    /// <summary>
    /// Manual unless set: saved entries from before automatic limits load as they were. Entries the user adds or
    /// imports are created in Auto (D-094).
    /// </summary>
    public LimitMode Limits { get; set; }

    /// <summary>
    /// Highest gil per unit to pay. In Manual, 0 means no ceiling: any price is accepted. In Auto, a nonzero value is a
    /// cap on the worked-out ceiling.
    /// </summary>
    public uint MaxUnitPrice { get; set; }

    /// <summary>
    /// Tax-inclusive gil this entry may spend in one run. In Manual, 0 means no item budget of its own. In Auto, a
    /// nonzero value is a cap on the worked-out budget.
    /// </summary>
    public uint MaxSpend { get; set; }

    /// <summary>True when nothing but the run budget limits what this entry pays: Manual with a limit left at 0.</summary>
    public bool Unlimited => Limits == LimitMode.Manual && (MaxUnitPrice == 0 || MaxSpend == 0);

    /// <summary>
    /// Why this entry cannot buy, or null when it is ready. Config-only: whether the item is marketable, can be HQ,
    /// or is duplicated is checked where the item sheet is available. <see cref="BuyRun"/> refuses the same cases.
    /// A zero ceiling or budget is allowed (D-062) and warned about in the UI; the run budget still applies.
    /// </summary>
    public string? SkipReason()
    {
        if (!Enabled) return "Disabled.";
        if (Quantity is < 1 or > MaxQuantity) return (KeepInStock ? "Stock level" : "Quantity") + " must be between 1 and 9,999.";
        return null;
    }

    /// <summary>The most units one entry, or several entries for one item together, may ask for.</summary>
    public const int MaxQuantity = 9999;
}

/// <summary>A named set of Buy List entries that is switched on, off or removed as one (D-086).</summary>
public sealed class BuyGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Where the group came from: "Manual" or "Teamcraft".</summary>
    public string Source { get; set; } = "Manual";
    public DateTimeOffset? ImportedAt { get; set; }
}

public sealed class BuyingSettings
{
    public bool Enabled { get; set; }

    /// <summary>
    /// The saved run budget. "Buy here" runs on it and refuses at 0. For a Shop run it is only an upper limit on the
    /// figure the player approves, and 0 means no saved limit: the approval alone caps that run (M18e, D-123).
    /// </summary>
    public uint MaxSpendPerRun { get; set; }

    /// <summary>
    /// What Shop adds to the estimated cost of the list when it proposes a run budget, because the live board differs
    /// from Universalis data (user decision 2026-11-28, D-123). The player sees and approves the whole figure.
    /// </summary>
    public int BudgetHeadroomPercent { get; set; } = 20;

    /// <summary>
    /// Limit a route to the worlds in <see cref="Worlds"/> (none ticked allows the whole data centre). The name
    /// predates M18e, when it also switched on a run that visited every ticked world in order; that run is gone
    /// (D-123), and the name is kept so saved values carry over.
    /// </summary>
    public bool CrossWorld { get; set; }

    /// <summary>Gil a world must save across all entries before a planned route will travel there (D-075).</summary>
    public uint MinWorldSavingGil { get; set; } = 2_000;

    /// <summary>
    /// What to type after /li when a world visit lands in a zone with no known market board, for example "limsa"
    /// (D-081). The user supplies it; nothing here guesses a destination. Empty does nothing. It teleports, so the
    /// game's usual teleport fee applies.
    /// </summary>
    public string ArrivalCommand { get; set; } = "";
    public bool ReturnHome { get; set; }
    public List<uint> Worlds { get; set; } = [];
    public List<BuyItem> Items { get; set; } = [];
    public List<BuyGroup> Groups { get; set; } = [];

    /// <summary>
    /// How far above the recent median sale an automatic ceiling goes (D-094), and "Set limits" too (D-088). The name
    /// predates automatic limits and is kept so saved values carry over.
    /// </summary>
    public int ImportMarginPercent { get; set; } = 20;

    /// <summary>
    /// Configuration Version 3 (D-094): entries saved before automatic limits load as Manual and keep their own, so
    /// nothing changes silently, except imported entries that still had none, which become Auto as imports now arrive.
    /// </summary>
    public void MigrateToLimitModes()
    {
        foreach (var item in Items.Where(i => (i.MaxUnitPrice == 0 || i.MaxSpend == 0) && GroupOf(i) is { Source: "Teamcraft" }))
            item.Limits = LimitMode.Auto;
    }

    /// <summary>
    /// Off (default): an item a reachable NPC sells for less is left for the player to buy there, and runs never pay
    /// the board more than the NPC charges (D-093, D-095). On: vendor prices are ignored and the board decides.
    /// </summary>
    public bool VendorItemsOnMarket { get; set; }

    /// <summary>
    /// Let the one stack that completes an entry's order go past the run budget, once per run (D-101, user decision).
    /// Ceilings, item budgets, NPC prices, gil and bag space still apply.
    /// </summary>
    public bool FinishOrderOverBudget { get; set; } = true;

    /// <summary>Count the last saddlebag reading as held stock (D-089).</summary>
    public bool StockCountsSaddlebag { get; set; } = true;

    /// <summary>Count retainer inventories, as last seen at the bell, as held stock (D-089).</summary>
    public bool StockCountsRetainers { get; set; } = true;

    /// <summary>Retainer stock older than this is shown but not counted (D-089).</summary>
    public int RetainerStockMaxAgeHours { get; set; } = 48;

    public Game.StockOptions StockOptions => new(StockCountsSaddlebag, StockCountsRetainers, RetainerStockMaxAgeHours);

    /// <summary>The entry's group, or null when it has none or names one that no longer exists.</summary>
    public BuyGroup? GroupOf(BuyItem item) => item.GroupId is { } id ? Groups.FirstOrDefault(g => g.Id == id) : null;

    /// <summary>
    /// An entry buys only when it and its group are both switched on, and, if it was imported, once it has limits
    /// (D-093).
    /// </summary>
    public bool Active(BuyItem item) => item.Enabled && GroupOf(item) is not { Enabled: false } &&
        !Import.BuyImport.NeedsLimits(this, item);
}
