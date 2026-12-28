namespace MarketPilot.Core.Config;

/// <summary>One entry in a sell list: what to sell and under which limits.</summary>
public sealed class SellItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public uint ItemId { get; set; }

    /// <summary>Display-only cache of the item name at the time it was added.</summary>
    public string ItemName { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    public ItemQuality Quality { get; set; } = ItemQuality.NqOnly;

    /// <summary>Most concurrent listings of this item across all retainers.</summary>
    public int MaxListings { get; set; } = 1;

    /// <summary>Units always kept back, never listed.</summary>
    public int Reserve { get; set; }

    /// <summary>Market board maximum units per listing (user-confirmed in game).</summary>
    public const int MaxMarketStack = 99;

    /// <summary>Units per listing. Values above <see cref="MaxMarketStack"/> from older configs are capped when used.</summary>
    public int StackSize { get; set; } = 1;

    [System.Text.Json.Serialization.JsonIgnore]
    public int ListingStackSize => Math.Clamp(StackSize, 1, MaxMarketStack);

    /// <summary>Lower lists first when retainer slots are limited. 0 is highest.</summary>
    public int Priority { get; set; } = 10;

    /// <summary>Removed from the list once its listings are posted and sold.</summary>
    public bool Temporary { get; set; }

    /// <summary>
    /// Hard floor in gil. Null means no typed floor: the run works one out when the automatic minimum is on (D-122),
    /// and otherwise the item is never listed (skipped and logged).
    /// </summary>
    private uint? minPrice;
    public uint? MinPrice { get => minPrice; set { minPrice = value; MinPriceRevision++; } }
    [System.Text.Json.Serialization.JsonIgnore] public int MinPriceRevision { get; private set; }

    /// <summary>Optional hard ceiling in gil.</summary>
    public uint? MaxPrice { get; set; }

    public PricingStrategy Strategy { get; set; } = PricingStrategy.GlobalDefault;

    /// <summary>Null inherits <see cref="SellingSettings.DefaultUndercut"/>.</summary>
    public UndercutSetting? UndercutOverride { get; set; }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (ItemId == 0) errors.Add("Item ID is required.");
        if (MaxListings < 1) errors.Add("Number of listings must be at least 1.");
        if (Reserve < 0) errors.Add("Reserve cannot be negative.");
        if (StackSize < 1) errors.Add("Stack size must be at least 1.");
        if (Priority < 0) errors.Add("Priority cannot be negative.");
        if (MinPrice is 0) errors.Add("Min price must be at least 1 gil.");
        if (MinPrice is { } min && MaxPrice is { } max && max < min)
            errors.Add("Max price must be greater than or equal to min price.");
        if (UndercutOverride != null) errors.AddRange(UndercutOverride.Validate());
        return errors;
    }

    /// <summary>
    /// Why this entry cannot be sold right now, or null if it is eligible.
    /// A missing floor is not a validation error (it is the default). It blocks selling unless the automatic minimum
    /// is on (D-122), when the run works the floor out itself.
    /// </summary>
    /// <param name="automaticMinimum"><see cref="SellingSettings.AutomaticMinPrice"/>, where a floor can be worked out.</param>
    public string? SkipReason(bool automaticMinimum = false)
    {
        if (!Enabled) return "Disabled.";
        var errors = Validate();
        if (errors.Count > 0) return "Invalid settings: " + string.Join(" ", errors);
        if (MinPrice is null && !automaticMinimum) return "No min price set; items without a floor are never listed.";
        return null;
    }

    /// <summary>True when this entry and <paramref name="other"/> target the same item and quality.</summary>
    public bool SameKey(SellItem other) => ItemId == other.ItemId && Quality == other.Quality;

    public SellItem Clone() => new()
    {
        Id = Id,
        ItemId = ItemId,
        ItemName = ItemName,
        Enabled = Enabled,
        Quality = Quality,
        MaxListings = MaxListings,
        Reserve = Reserve,
        StackSize = StackSize,
        Priority = Priority,
        Temporary = Temporary,
        MinPrice = MinPrice,
        MaxPrice = MaxPrice,
        Strategy = Strategy,
        UndercutOverride = UndercutOverride?.Clone(),
    };

    /// <summary>Default entry for a newly added item: full stack (at most 99), quality taken from the source.</summary>
    public static SellItem CreateDefault(uint itemId, string name, bool isHq, uint maxStackSize) => new()
    {
        ItemId = itemId,
        ItemName = name,
        Quality = isHq ? ItemQuality.HqOnly : ItemQuality.NqOnly,
        StackSize = (int)Math.Clamp(maxStackSize, 1u, (uint)MaxMarketStack),
    };
}
