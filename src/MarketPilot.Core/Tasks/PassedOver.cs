namespace MarketPilot.Core.Tasks;

/// <summary>Why a piece the player holds cannot go on the market, most helpful reason first.</summary>
public enum PassReason { Materia, Worn, Collectable, Crest, Wearing, ArmouryChest }

/// <summary>
/// Which held items a sell run passes over, and what to say about each (D-135). Before this, only a melded piece was
/// explained: a worn one, or one in the Armoury Chest, was left alone without a word.
/// </summary>
public static class PassedOver
{
    /// <summary>
    /// One reason per item and quality. Materia is always named. The others are named only when nothing of that item and
    /// quality can be sold: a spare in the Armoury Chest is no news while another one is being listed.
    /// </summary>
    public static IReadOnlyList<(uint ItemId, bool Hq, PassReason Reason)> Report(
        IEnumerable<(uint ItemId, bool Hq, PassReason Reason)> held, IReadOnlySet<(uint ItemId, bool Hq)> sellable) =>
        held.Where(h => h.Reason == PassReason.Materia || !sellable.Contains((h.ItemId, h.Hq)))
            .GroupBy(h => (h.ItemId, h.Hq))
            .Select(g => (g.Key.ItemId, g.Key.Hq, g.Min(h => h.Reason)))
            .ToList();

    public static string Explain(PassReason reason, bool hq)
    {
        var one = hq ? "HQ" : "NQ";
        return reason switch
        {
            PassReason.Materia => $"The {one} one in your bags has materia in it, so it is left alone: it would sell at the plain " +
                                  "item's price. Remove the materia first to sell it.",
            PassReason.Worn => $"The {one} one in your bags has been worn, and worn gear cannot go on the market board.",
            PassReason.Collectable => $"The {one} one in your bags is a collectable, which cannot go on the market board.",
            PassReason.Crest => $"The {one} one in your bags has a company crest on it, so it is left alone. Remove the crest first to sell it.",
            PassReason.Wearing => $"You are wearing the {one} one. I only sell from your main bags.",
            _ => $"The {one} one is in your Armoury Chest. I only sell from your main bags: move it there first.",
        };
    }
}
