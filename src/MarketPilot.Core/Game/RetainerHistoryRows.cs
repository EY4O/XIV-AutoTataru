using System.Globalization;

namespace MarketPilot.Core.Game;

public sealed record RetainerHistoryRow(uint ItemId, string Name, bool Hq, int Quantity,
    long NetTotal, DateTimeOffset SoldAt, string Buyer);

/// <summary>Decode only the history slices proven by the 2026-09-22 probe (D-049).</summary>
public static class RetainerHistoryRows
{
    public static RetainerHistoryRow[] Decode(int count, IReadOnlyList<int> numbers,
        IReadOnlyList<string> text, DateTimeOffset now, Func<uint, string?> itemName)
    {
        if (count is < 0 or > 20 || numbers.Count != count * 7 || text.Count != count * 5)
            throw new InvalidDataException("Unexpected sale-history row layout.");
        var rows = new RetainerHistoryRow[count];
        for (var row = 0; row < count; row++)
        {
            var n = row * 7; var s = row * 5;
            var id = numbers[n + 5];
            if (id <= 0 || numbers[n + 3] is < 0 or > 1 || numbers[n] < 0 || numbers[n + 4] <= 0)
                throw new InvalidDataException($"Invalid sale-history values in row {row}.");
            var name = itemName((uint)id) ?? throw new InvalidDataException($"Unknown history item {id}.");
            var hq = numbers[n + 3] == 1;
            var sold = DateTimeOffset.FromUnixTimeSeconds(numbers[n + 4]);
            var quantity = 1; // Verified: the game's quantity string is empty for single items.
            if (text[s + 1].Length != 0 && !int.TryParse(text[s + 1], NumberStyles.None, CultureInfo.InvariantCulture, out quantity))
                throw new InvalidDataException($"Invalid sale quantity in row {row}.");
            var shownName = text[s + 4].Trim();
            var shownHq = shownName.EndsWith('\uE03C');
            if (shownHq) shownName = shownName[..^1].TrimEnd();
            // The installed English client uses local time with a.m./p.m.; other formats fail closed.
            var shownTime = sold.ToLocalTime().ToString("M/d h:mm tt", CultureInfo.InvariantCulture)
                .Replace("AM", "a.m.").Replace("PM", "p.m.");
            if (quantity is < 1 or > 99 || sold > now.AddSeconds(30) || string.IsNullOrWhiteSpace(text[s + 2]) ||
                text[s + 2].Length > 64 || shownName != name || shownHq != hq || text[s + 3] != shownTime ||
                !long.TryParse(text[s].TrimEnd('\uE049'), NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var total) || total != numbers[n])
                throw new InvalidDataException($"Sale-history text and values disagree in row {row}; no rows imported.");
            rows[row] = new((uint)id, name, hq, quantity, total, sold, text[s + 2]);
        }
        return rows;
    }
}
