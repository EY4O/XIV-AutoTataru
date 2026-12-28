using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MarketPilot.Core.Config;
using MarketPilot.Core.Game;
using MarketPilot.Core.Pricing;

namespace MarketPilot.UI;

public sealed class MarketTabs(Plugin plugin)
{
    private readonly string[] filters = ["", "", "", ""];
    private readonly string[] fromDates = ["", ""];
    private readonly string[] toDates = ["", ""];
    private sealed record Row(uint ItemId, bool Hq, object?[] Cells, string? Key = null);
    private bool groupHistory;

    public void DrawInventory()
    {
        Filter(0);
        ImGui.SameLine();
        ImGui.TextDisabled("Main bags only" + (plugin.Observations.InventoryReadAt is { } time
            ? $", read at {time.ToLocalTime():HH:mm:ss}." : ". Log in to read them."));
        Table("inventory", ["Item", "Quality", "Quantity", "Bag", "Slot"],
            plugin.Observations.Inventory.Select(i => new Row(i.ItemId, i.Hq,
                [i.Name, i.Hq ? "HQ" : "NQ", i.Quantity, i.Container, i.Slot + 1])), filters[0]);
    }

    private readonly HashSet<ulong> open = [];
    private bool showUnavailable = true;
    private bool flatList;
    private string retainerFilter = "";

    /// <summary>Text cell with optional colour and tooltip; sorts by <see cref="SortKey"/>.</summary>
    /// <param name="Pill">Drawn as a status pill in this tone (D-111), instead of plain or coloured text.</param>
    private sealed record Cell(string Text, object? SortKey, Vector4? Color = null, string? Tooltip = null, Tone? Pill = null)
        : IComparable
    {
        public int CompareTo(object? other) => other is Cell c ? MarketTabs.Compare(SortKey, c.SortKey) : 1;
        public override string ToString() => Text;
    }

    /// <summary>
    /// Retainers tab (D-042/D-044): summary strip, one toolbar, one line per retainer with gil
    /// and a slots bar, expandable to its listings with a Market badge. Saved data is display only.
    /// </summary>
    public void DrawRetainers()
    {
        var character = plugin.CurrentCharacter;
        var records = plugin.Observations.Roster.For(character?.ContentId ?? 0);
        if (plugin.Observations.Roster.Error is { } error) ImGui.TextColored(Theme.Danger, error);
        if (records.Count == 0)
        {
            Theme.Empty(FontAwesomeIcon.Users, character == null ? "Log in to see your retainers" : "No retainers seen yet",
                "Open a summoning bell once and I will read your retainer list.");
            return;
        }

        // Summary strip.
        var totals = RetainerView.Summarize(records);
        Theme.Tiles(("Gil on retainers", totals.Gil.ToString("N0"), Tone.Accent),
            ("Slots selling", $"{totals.Selling} of {totals.Slots}", Tone.Neutral),
            ("Retainers active", $"{totals.Available} of {totals.Total}", Tone.Neutral));

        // Toolbar.
        ImGui.BeginDisabled(plugin.Observations.Comparing);
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.SyncAlt, "Refresh prices")) plugin.Observations.ComparePrices();
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("Fetch Universalis data for listed items. Used only where no in-game comparison exists yet.");
        ImGui.SameLine();
        if (plugin.Observations.ComparisonStatus.Contains("failed", StringComparison.OrdinalIgnoreCase))
            ImGui.TextColored(Theme.Danger, plugin.Observations.ComparisonStatus);
        else ImGui.TextDisabled(plugin.Observations.Comparing ? "checking…" :
            plugin.Observations.LastComparisonAt is { } checkedAt ? $"checked {Age(checkedAt)}" : "not checked");
        Widgets.SameLineIfRoom(Widgets.Px(260)); ImGui.SetNextItemWidth(Widgets.Px(260));
        ImGui.InputTextWithHint("##retainerFilter", "Filter retainer or item", ref retainerFilter, 128);
        Widgets.SameLineIfRoom(Widgets.Px(330)); ImGui.Checkbox("Show inactive", ref showUnavailable);
        ImGui.SameLine(); ImGui.Checkbox("Flat list", ref flatList);
        ImGui.SameLine(); var expandAll = ImGuiComponents.IconButton("expandAll", FontAwesomeIcon.PlusSquare);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Expand all");
        ImGui.SameLine(); var collapseAll = ImGuiComponents.IconButton("collapseAll", FontAwesomeIcon.MinusSquare);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Collapse all");
        ImGui.SameLine(); ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Listings update while each retainer's market is open (Sell All, AutoRetainer turns, or opening it yourself).\n" +
                "Saved listings are display only and labelled with their age; selling always re-reads the game.\n" +
                "Market: the newest in-game comparison from a sell run; Universalis is a labelled fallback.");

        var rows = RetainerView.Filter(records, retainerFilter, showUnavailable);
        var ownNames = records.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (flatList)
        {
            Table("flatListings", ["Item", "Retainer", "Qty", "Price", "Market", "Min", "Set"],
                rows.SelectMany(r => ListingRows(r.Record, ownNames, true)), retainerFilter);
            return;
        }

        foreach (var row in rows)
        {
            var record = row.Record;
            using var id = ImRaii.PushId(record.RetainerId.ToString());
            if (expandAll || row.MatchedItem) open.Add(record.RetainerId);
            if (collapseAll) open.Remove(record.RetainerId);
            using (Theme.Card("##retainer")) DrawRetainer(row, ownNames);
        }
    }

    /// <summary>One retainer's card: name, gil, slots and age on one line, with the listings under it when opened.</summary>
    private void DrawRetainer(RetainerView.Row row, IReadOnlySet<string> ownNames)
    {
        var record = row.Record;
        var left = ImGui.GetCursorPosX();
        var wide = ImGui.GetContentRegionAvail().X;
        void Column(float share) { ImGui.SameLine(); ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), left + wide * share)); }
        ImGui.AlignTextToFramePadding();
        if (!record.Available)
        {
            ImGui.TextDisabled(record.Name);
            Column(0.28f); Theme.Pill("Inactive", Tone.Neutral);
            return;
        }
        ImGui.SetNextItemOpen(open.Contains(record.RetainerId), ImGuiCond.Always);
        var expanded = ImGui.TreeNodeEx("##node", ImGuiTreeNodeFlags.SpanAvailWidth | ImGuiTreeNodeFlags.AllowItemOverlap |
            ImGuiTreeNodeFlags.NoTreePushOnOpen, record.Name);
        if (ImGui.IsItemClicked()) { if (!open.Remove(record.RetainerId)) open.Add(record.RetainerId); }
        Column(0.28f); ImGui.TextUnformatted($"{record.Gil:N0} gil");
        Column(0.48f);
        var observed = record.ListingsObservedAt != null;
        ImGui.ProgressBar(observed ? record.Listings.Length / 20f : 0f, new Vector2(Widgets.Px(160), ImGui.GetFrameHeight()),
            observed ? $"{record.Listings.Length} / 20 slots" : "? / 20 slots");
        // The game's own count lags after our listings (D-035); show it when it differs.
        if (observed && record.NativeCount != record.Listings.Length)
        { ImGui.SameLine(); ImGui.TextDisabled($"(game: {record.NativeCount})"); }
        Column(0.78f);
        ImGui.TextDisabled(record.ListingsObservedAt is { } seen ? $"seen {Age(seen)}" : "never seen");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(record.ListingsObservedAt is { } at
                ? $"Listings observed {Age(at)} ({at.ToLocalTime():yyyy-MM-dd HH:mm})."
                : "Never observed: open this retainer's market or run Sell All.");
        if (!expanded) return;
        if (!observed) ImGui.TextDisabled("Never observed: open this retainer's market or run Sell All.");
        else if (record.Listings.Length == 0) ImGui.TextDisabled("Nothing listed.");
        else Table($"listings{record.RetainerId}", ["Item", "Qty", "Price", "Market", "Min", "Set"],
            ListingRows(record, ownNames, false), row.MatchedItem ? retainerFilter : "", scroll: false, widths: [260, 50, 90, 120, 100, 90]);
    }

    private IEnumerable<Row> ListingRows(RetainerRecord record, IReadOnlySet<string> ownNames, bool flat)
    {
        var entries = plugin.Settings.EffectiveSellList(plugin.CurrentCharacter?.ContentId ?? 0);
        foreach (var l in record.Listings.OrderBy(l => l.Slot))
        {
            var quality = l.Hq ? ItemQuality.HqOnly : ItemQuality.NqOnly;
            var entry = entries.FirstOrDefault(i => i.ItemId == l.ItemId && i.Quality == quality) ??
                        entries.FirstOrDefault(i => i.ItemId == l.ItemId && i.Quality == ItemQuality.Any);
            var (min, minCell) = MinFor(entry, l);
            var market = MarketCell(l, min, ownNames);
            plugin.Configuration.ListingStamps.TryGetValue($"{record.RetainerId}:{l.Slot}", out var stamp);
            DateTimeOffset? setAt = stamp != null && stamp.ItemId == l.ItemId && stamp.Hq == l.Hq &&
                stamp.Quantity == l.Quantity && stamp.Price == l.UnitPrice ? stamp.At : null;
            var set = new Cell(setAt is { } at ? Short(at) : "—", setAt,
                Tooltip: setAt is { } t ? $"Listed or repriced by AutoTataru {Age(t)}." : "Not set by AutoTataru.");
            var name = l.Hq ? l.Name + " HQ" : l.Name;
            yield return flat
                ? new Row(l.ItemId, l.Hq, [name, record.Name, l.Quantity, l.UnitPrice, market, minCell, set])
                : new Row(l.ItemId, l.Hq, [name, l.Quantity, l.UnitPrice, market, minCell, set]);
        }
    }

    /// <summary>
    /// A listing's floor for the Min column and the Market badge: the entry's typed minimum, or what the automatic one
    /// last came to for this item and quality (D-122). Always a Cell, so the column sorts as one type.
    /// </summary>
    private (uint? Value, Cell? Cell) MinFor(SellItem? entry, RetainerListing listing)
    {
        if (entry == null) return (null, null);
        if (entry.MinPrice is { } typed) return (typed, new Cell(typed.ToString("N0"), typed));
        if (!plugin.Settings.Selling.AutomaticMinPrice) return (null, null);
        return plugin.AutoFloors.Get(listing.ItemId, listing.Hq) is { Floor: { } floor } last
            ? (floor, new Cell($"Auto {floor:N0}", floor,
                Tooltip: $"Automatic minimum price from the comparison {Age(last.At)} ({last.Reason}). Every run works it out again."))
            : (null, new Cell("Auto", 0u, Tooltip: "Automatic minimum price: worked out when a sell run compares this item."));
    }

    /// <summary>Badge from the newest in-game comparison; Universalis (own retainers excluded by name) as labelled fallback.</summary>
    private Cell MarketCell(RetainerListing listing, uint? min, IReadOnlySet<string> ownNames)
    {
        int? lowest = null; string source; var compared = true;
        if (plugin.Observations.Roster.Quote(listing.ItemId, listing.Hq) is { } quote)
        {
            lowest = quote.LowestCompetitor;
            source = $"In-game comparison {Age(quote.CapturedAt)}";
        }
        else if (plugin.Observations.MarketFor(listing.ItemId, listing.Hq) is { } market)
        {
            lowest = market.Data.Listings?.Where(m => (m.Hq == listing.Hq || !listing.Hq) && m.PricePerUnit > 0 &&
                !ownNames.Contains(m.RetainerName ?? "")).Select(m => (int?)m.PricePerUnit).Min();
            source = $"Universalis fallback, checked {Age(market.FetchedAt)}";
        }
        else { compared = false; source = "No comparison yet: run Sell All or Refresh prices."; }
        var badge = RetainerView.Evaluate(listing.UnitPrice, compared, lowest, min);
        var tone = badge.Standing switch
        {
            RetainerView.Standing.Lowest => Tone.Success,
            RetainerView.Standing.Over => Tone.Warning,
            _ => Tone.Neutral,
        };
        var detail = lowest is { } l ? $"lowest competitor {l:N0}" : compared ? "no competing ask" : "";
        return new Cell(badge.ToString(), badge, Tooltip: detail.Length == 0 ? source : $"{source}: {detail}.", Pill: tone);
    }

    private static string Short(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return local.Date == DateTimeOffset.Now.Date ? local.ToString("HH:mm") : local.ToString("MM-dd HH:mm");
    }

    private static string Age(DateTimeOffset time)
    {
        var age = DateTimeOffset.UtcNow - time;
        return age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{age.TotalMinutes:0} min ago" :
            age.TotalDays < 1 ? $"{age.TotalHours:0} h ago" : $"{age.TotalDays:0} d ago";
    }

    public void DrawHistory()
    {
        if (plugin.Observations.History.Error is { } error)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Danger)) ImGui.TextWrapped(error);
        var tiles = ImGui.GetCursorPos();
        ImGui.Dummy(new Vector2(0, historyTiles)); // filled in below, once the filters have been read
        Filter(2);
        ImGui.SameLine(); ImGui.Checkbox("Group by item", ref groupHistory);
        ImGui.SameLine(); ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Amounts are after fees.\nWindow: the actual sale time and buyer (hover When).\n" +
                "Confirmed: when the sale notice was received.\nInferred: worked out from listings and gil.\n" +
                "History is collected during Sell All and AutoRetainer visits.");
        var sales = FilterSales(0).Where(s => filters[2].Length == 0 ||
            $"{s.Name} {s.ItemId} {(s.Hq ? "HQ" : "NQ")} {s.Retainer ?? "Unknown"} {s.Source} {s.World} {s.Buyer}"
                .Contains(filters[2], StringComparison.OrdinalIgnoreCase)).OrderByDescending(s => s.Time).ToArray();
        var below = ImGui.GetCursorPos();
        ImGui.SetCursorPos(tiles);
        Theme.Tiles(("Earned, after fees", $"{sales.Sum(s => s.NetTotal):N0} gil", Tone.Accent),
            ("Items sold", $"{sales.Sum(s => (long)s.Quantity):N0}", Tone.Neutral), ("Sales", $"{sales.Length:N0}", Tone.Neutral));
        historyTiles = ImGui.GetCursorPosY() - tiles.Y - ImGui.GetStyle().ItemSpacing.Y;
        ImGui.SetCursorPos(below);
        if (plugin.Observations.Roster.Taxes is not { } tax || tax.ValidUntil <= DateTimeOffset.UtcNow)
            using (ImRaii.PushColor(ImGuiCol.Text, Theme.Muted))
                ImGui.TextWrapped("Inference needs current taxes: view market tax rates at a retainer vocate on your home world, then visit retainers.");
        var rows = groupHistory
            ? sales.GroupBy(s => (s.ItemId, s.Hq)).Select(g =>
            {
                var summary = SaleSummary.From(g)[0];
                var names = g.Select(s => s.Retainer ?? "Unknown").Distinct().ToArray();
                var source = string.Join(" + ", g.Select(s => s.Source.ToString()).Distinct().Order());
                return new Row(summary.ItemId, summary.Hq,
                    [summary.Name, summary.Hq ? "HQ" : "", summary.Quantity, summary.AverageNetPrice,
                     new Cell(summary.NetTotal.ToString("N0"), summary.NetTotal),
                     new Cell(names.Length == 1 ? names[0] : "Multiple", string.Join(", ", names), Tooltip: string.Join(", ", names)),
                     new Cell(Short(summary.LastSeen), summary.LastSeen, Tooltip: "Latest sale time (window), receipt (notice), or detection (inference) in this group."), source],
                    $"group:{summary.ItemId}:{summary.Hq}");
            })
            : sales.Select(s => new Row(s.ItemId, s.Hq,
                [s.Name, s.Hq ? "HQ" : "", s.Quantity,
                 new Cell(s.NetUnitPrice.ToString("N2"), s.NetUnitPrice,
                     Tooltip: s.ListedUnitPrice is { } price ? $"After fees. Listed at {price:N0} gil/unit." : "After fees. Gross listing price is unavailable."),
                 new Cell(s.NetTotal.ToString("N0"), s.NetTotal),
                 new Cell(s.Retainer ?? "Unknown", s.Retainer, Tooltip: s.Source == SaleSource.Window ? "Read from this retainer's Sale History window." : s.Retainer != null ? "Retainer attribution inferred from the snapshot." : "Notice does not identify the retainer."),
                 new Cell(Short(s.Time), s.Time, Tooltip: s.Source == SaleSource.Window
                     ? $"Sold {s.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}\nBuyer: {s.Buyer}\nRead from the retainer's Sale History window."
                     : $"{(s.Source == SaleSource.Inferred ? "Detected" : "Notice received")} {s.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}; actual sale time unavailable."),
                 s.Source.ToString()], s.Id.ToString()));
        Table(groupHistory ? "historyGrouped" : "history", ["Item", "HQ", "Qty", groupHistory ? "Avg price" : "Unit price", "Total", "Retainer", "When", "Source"],
            rows, "", widths: [220, 40, 55, 100, 110, 135, 110, 125], newestFirst: 6);
    }

    /// <summary>How tall the sale figures were when last drawn; they sit above the filters that decide them.</summary>
    private float historyTiles;

    private void Filter(int index)
    {
        ImGui.SetNextItemWidth(Widgets.Px(300));
        ImGui.InputTextWithHint($"##filter{index}", "Filter name, retainer, quality or item ID", ref filters[index], 128);
    }

    private IEnumerable<SaleRecord> FilterSales(int index)
    {
        Widgets.SameLineIfRoom(Widgets.Px(270)); ImGui.SetNextItemWidth(Widgets.Px(130));
        ImGui.InputTextWithHint($"##from{index}", "From yyyy-MM-dd", ref fromDates[index], 10);
        ImGui.SameLine(); ImGui.SetNextItemWidth(Widgets.Px(130));
        ImGui.InputTextWithHint($"##to{index}", "To yyyy-MM-dd", ref toDates[index], 10);
        var fromOk = DateOnly.TryParseExact(fromDates[index], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from);
        var toOk = DateOnly.TryParseExact(toDates[index], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to);
        if ((!fromOk && fromDates[index].Length > 0) || (!toOk && toDates[index].Length > 0) || (fromOk && toOk && from > to))
        { ImGui.TextWrapped("Enter valid dates with From no later than To."); return []; }
        var character = plugin.CurrentCharacter?.ContentId ?? 0;
        return plugin.Observations.History.Sales.Where(s => s.CharacterId == character &&
            (!fromOk || DateOnly.FromDateTime(s.Time.LocalDateTime) >= from) &&
            (!toOk || DateOnly.FromDateTime(s.Time.LocalDateTime) <= to));
    }

    private void Table(string id, string[] columns, IEnumerable<Row> source, string filter, bool scroll = true,
        float[]? widths = null, int newestFirst = -1)
    {
        var rows = source.Where(r => filter.Length == 0 || r.ItemId.ToString().Contains(filter) ||
            r.Cells.Any(c => c?.ToString()?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        if (scroll && rows.Count == 0)
        {
            Theme.Empty(FontAwesomeIcon.Search, "Nothing to show", "There is nothing here yet, or no row matches the filter.");
            return;
        }
        if (scroll) ImGui.TextDisabled($"{rows.Count:N0} rows. Click a column header to sort; right-click an item for actions.");
        // Nested tables (inside an expanded retainer) size to their rows instead of scrolling.
        var flags = ImGuiTableFlags.RowBg | Widgets.TableLines | ImGuiTableFlags.Resizable |
            (scroll ? ImGuiTableFlags.SizingFixedFit : ImGuiTableFlags.SizingStretchProp) | ImGuiTableFlags.Sortable;
        if (scroll) flags |= ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX;
        using var table = ImRaii.Table(id + "Rows", columns.Length, flags,
            new Vector2(0, scroll ? Math.Max(ImGui.GetContentRegionAvail().Y, ImGui.GetFrameHeightWithSpacing() * 6) : 0));
        if (!table.Success) return;
        if (scroll) ImGui.TableSetupScrollFreeze(1, 1);
        // Nested tables share the width they have; the others keep theirs and scroll sideways when the window is narrow.
        for (var i = 0; i < columns.Length; i++) ImGui.TableSetupColumn(columns[i],
            (scroll ? ImGuiTableColumnFlags.WidthFixed : ImGuiTableColumnFlags.WidthStretch) | (i == newestFirst ? ImGuiTableColumnFlags.DefaultSort | ImGuiTableColumnFlags.PreferSortDescending : 0),
            Widgets.Px(widths != null ? widths[i] : i == 0 ? 260 : 130));
        ImGui.TableHeadersRow();
        var sort = ImGui.TableGetSortSpecs();
        if (!sort.IsNull && sort.SpecsCount > 0)
        {
            var column = sort.Specs.ColumnIndex;
            var descending = sort.Specs.SortDirection == ImGuiSortDirection.Descending;
            if (column >= 0 && column < columns.Length)
                rows.Sort((a, b) => descending ? Compare(b.Cells[column], a.Cells[column]) : Compare(a.Cells[column], b.Cells[column]));
            sort.SpecsDirty = false;
        }
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            using var rowId = ImRaii.PushId(row.Key ?? index.ToString());
            ImGui.TableNextRow();
            for (var column = 0; column < row.Cells.Length; column++)
            {
                ImGui.TableNextColumn();
                if (column == 0)
                {
                    ImGui.AlignTextToFramePadding();
                    Widgets.ItemRow(plugin, row.ItemId, row.Hq, Format(row.Cells[column]), false);
                    if (ImGui.BeginPopupContextItem("actions"))
                    {
                        try
                        {
                            if (ImGui.MenuItem("Add to sell list", false, !plugin.RunActive))
                                plugin.AddItem(row.ItemId, row.Hq, plugin.Configuration.HoverAddsToCharacterList, "Read-only table");
                            if (ImGui.MenuItem("Open in Universalis"))
                            {
                                try { Process.Start(new ProcessStartInfo($"https://universalis.app/market/{row.ItemId}") { UseShellExecute = true }); }
                                catch (Exception ex) { plugin.Decisions.Record("Open link", "Failed", ex.Message); }
                            }
                        }
                        finally { ImGui.EndPopup(); }
                    }
                }
                else if (row.Cells[column] is Cell cell)
                {
                    if (cell.Pill is { } tone) Theme.Pill(cell.Text, tone);
                    else if (cell.Color is { } color) ImGui.TextColored(color, cell.Text);
                    else if (cell.SortKey is IConvertible and not string) Widgets.Number(cell.Text);
                    else ImGui.TextUnformatted(cell.Text);
                    if (cell.Tooltip != null && ImGui.IsItemHovered()) ImGui.SetTooltip(cell.Tooltip);
                }
                else if (row.Cells[column] is IConvertible number and not string) Widgets.Number(Format(number));
                else ImGui.TextUnformatted(Format(row.Cells[column]));
            }
        }
    }

    internal static int Compare(object? a, object? b) => a == null ? (b == null ? 0 : -1) : b == null ? 1 :
        a is string text ? StringComparer.OrdinalIgnoreCase.Compare(text, b.ToString()) : ((IComparable)a).CompareTo(b);
    private static string Format(object? value) => value switch
    {
        null => "—", DateTimeOffset time => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
        decimal number => number.ToString("N2"), int or uint or long or ulong => string.Format("{0:N0}", value), _ => value.ToString() ?? "—",
    };
    private static DateTimeOffset? UploadTime(long? milliseconds) => milliseconds is > 0 and <= 253402300799999
        ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Value) : null;
}
