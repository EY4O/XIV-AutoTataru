namespace MarketPilot.Core.Config;

public sealed class UndercutSetting
{
    public UndercutMode Mode { get; set; } = UndercutMode.Flat;

    /// <summary>Gil when <see cref="UndercutMode.Flat"/>, percent (0–100) when <see cref="UndercutMode.Percent"/>.</summary>
    public decimal Amount { get; set; } = 1;

    public static UndercutSetting OneGil() => new() { Mode = UndercutMode.Flat, Amount = 1 };

    public UndercutSetting Clone() => new() { Mode = Mode, Amount = Amount };

    public IEnumerable<string> Validate()
    {
        if (Amount < 0)
            yield return "Undercut amount cannot be negative.";
        if (Mode == UndercutMode.Percent && Amount >= 100)
            yield return "Percent undercut must be below 100.";
    }

    public override string ToString() => Mode == UndercutMode.Flat ? $"{Amount:0} gil" : $"{Amount:0.##}%";
}
