using System.Globalization;
using System.Text.RegularExpressions;

namespace MarketPilot.Core.Import;

/// <param name="Section">The Teamcraft panel the line came from ("Gathering", "Crystals"…), or null before any header.</param>
public sealed record TeamcraftLine(int Quantity, string Name, string? Section);

/// <summary>
/// Text copied with Teamcraft's "Copy as text" button (D-088). Its source writes a panel as a title line ending in
/// " :" followed by one "Nx Item name" line per item still needed; the crystals panel writes "Crystals" and then the
/// same lines. Several panels may be pasted at once. The same item named twice is added together.
/// </summary>
public sealed record TeamcraftText(IReadOnlyList<TeamcraftLine> Lines, IReadOnlyList<string> Rejected)
{
    private static readonly Regex Row = new(@"^(\d+)\s*x\s+(.+)$", RegexOptions.CultureInvariant);

    public static TeamcraftText Parse(string text)
    {
        var raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()).ToArray();
        var lines = new List<TeamcraftLine>();
        var rejected = new List<string>();
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string? section = null;
        for (var i = 0; i < raw.Length; i++)
        {
            var line = raw[i];
            if (line.Length == 0) continue;
            var match = Row.Match(line);
            if (match.Success)
            {
                if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) ||
                    quantity < 1)
                {
                    rejected.Add($"{line} (quantity must be a whole number from 1)");
                    continue;
                }
                var name = match.Groups[2].Value.Trim();
                if (byName.TryGetValue(name, out var index))
                    lines[index] = lines[index] with { Quantity = (int)Math.Min((long)lines[index].Quantity + quantity, int.MaxValue) };
                else
                {
                    byName[name] = lines.Count;
                    lines.Add(new(quantity, name, section));
                }
                continue;
            }
            var next = raw.Skip(i + 1).FirstOrDefault(l => l.Length > 0);
            if (line.EndsWith(':') || (next != null && Row.IsMatch(next)))
            {
                section = line.TrimEnd(':').TrimEnd();
                continue;
            }
            rejected.Add($"{line} (not a Teamcraft \"3x Item name\" line)");
        }
        return new(lines, rejected);
    }
}
