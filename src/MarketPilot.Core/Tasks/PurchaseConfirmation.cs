using System.Globalization;
using System.Text.RegularExpressions;

namespace MarketPilot.Core.Tasks;

/// <summary>
/// Checks the game's purchase question before it is confirmed (D-059, M16). Numbers are read as whole numbers whatever
/// their digit grouping, so "4,200", "4.200" and "4 200" (no-break space) are all 4200: neither the Windows region
/// settings nor a number that merely contains the expected one ("2,100" for 100) can pass or fail a check.
/// </summary>
public static partial class PurchaseConfirmation
{
    /// <summary>Why the question must not be confirmed, or null when it states this purchase.</summary>
    /// <param name="itemName">Checked as text, so English only for now (A-003); empty skips it.</param>
    public static string? Problem(string question, uint quantity, ulong total, string itemName)
    {
        var numbers = Numbers(question);
        if (quantity > 1 && !numbers.Contains(quantity))
            return $"The confirmation does not mention {quantity} units";
        if (itemName.Length > 0 && !question.Contains(itemName, StringComparison.OrdinalIgnoreCase))
            return $"The confirmation does not name {itemName}";
        // Every confirmation seen live states the tax-inclusive total ("for 4,200 gil (200 fee included)"), so it is
        // required rather than checked only when the word "gil" appears.
        if (!numbers.Contains(total))
            return $"The confirmation's price is not the expected {total.ToString("N0", CultureInfo.InvariantCulture)} gil";
        return null;
    }

    /// <summary>The game's HQ mark in item names (Dalamud SeIconChar.HighQuality).</summary>
    public const char HqMark = '\uE03C';

    /// <summary>
    /// Why the question names the wrong quality, or null (D-131). Only an HQ mark on a purchase of an NQ item refuses:
    /// no HQ question has been recorded yet, so a missing mark on an HQ purchase proves nothing. The row that was clicked
    /// has already been matched on quality, price, quantity and retainer.
    /// </summary>
    /// <param name="rawQuestion">The question before the game's symbols are taken out of it.</param>
    public static string? QualityProblem(string rawQuestion, bool hq) =>
        !hq && rawQuestion.Contains(HqMark) ? "The confirmation names an HQ item and this purchase is NQ" : null;

    /// <summary>Every whole number in the text. Groups of three digits joined by , . ' or a no-break space are one number.</summary>
    public static IReadOnlySet<ulong> Numbers(string text) => WholeNumber().Matches(text)
        .Select(m => ulong.TryParse(string.Concat(m.Value.Where(char.IsAsciiDigit)), NumberStyles.None,
            CultureInfo.InvariantCulture, out var n) ? n : (ulong?)null)
        .OfType<ulong>().ToHashSet();

    [GeneratedRegex(@"(?<!\d)\d{1,3}(?:[,.'  ]\d{3})+(?!\d)|\d+", RegexOptions.CultureInvariant)]
    private static partial Regex WholeNumber();
}
