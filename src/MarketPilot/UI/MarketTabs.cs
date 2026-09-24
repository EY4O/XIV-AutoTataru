using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Textures;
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
        ImGui.TextWrapped("Main inventory bags only. Right-click an item name to add it to the sell list or open Universalis.");
        ImGui.TextDisabled(plugin.Observations.InventoryReadAt is { } time ? $"Observed {time.ToLocalTime():HH:mm:ss}" : "Log in to read inventory.");
        Filter(0);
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
            ImGui.TextWrapped(character == null ? "Log in to see your retainers." :
                "No retainers saved yet. Open a summoning bell to read your retainer list.");
            return;
        }

        // Summary strip.
        var totals = RetainerView.Summarize(records);
        ImGui.Text($"{totals.Gil:N0} gil   ·   {totals.Selling} of {totals.Slots} slots selling   ·   {totals.Available} of {totals.Total} retainers active");
        ImGui.SameLine(); ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Listings update while each retainer's market is open (Sell All, AutoRetainer turns, or opening it yourself).\n" +
                "Saved listings are display only and labelled with their age; selling always re-reads the game.\n" +
                "Market: the newest in-game comparison from a sell run; Universalis is a labelled fallback.");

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
        ImGui.SameLine(); ImGui.SetNextItemWidth(260 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("##retainerFilter", "Filter retainer or item", ref retainerFilter, 128);
        ImGui.Checkbox("Show inactive", ref showUnavailable);
        ImGui.SameLine(); ImGui.Checkbox("Flat list", ref flatList);
        ImGui.SameLine(); var expandAll = ImGuiComponents.IconButton("expandAll", FontAwesomeIcon.PlusSquare);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Expand all");
        ImGui.SameLine(); var collapseAll = ImGuiComponents.IconButton("collapseAll", FontAwesomeIcon.MinusSquare);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Collapse all");
        ImGui.Separator();

        var rows = RetainerView.Filter(records, retainerFilter, showUnavailable);
        var ownNames = records.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (flatList)
        {
            Table("flatListings", ["Item", "Retainer", "Qty", "Price", "Market", "Min", "Set"],
                rows.SelectMany(r => ListingRows(r.Record, ownNames, true)), retainerFilter);
            return;
        }

        var scale = ImGuiHelpers.GlobalScale;
        float gilColumn = 330 * scale, sellingColumn = 470 * scale;
        ImGui.TextDisabled("Retainer");
        ImGui.SameLine(gilColumn); ImGui.TextDisabled("Gil");
        ImGui.SameLine(sellingColumn); ImGui.TextDisabled("Items selling");
        foreach (var row in rows)
        {
            var record = row.Record;
            using var id = ImRaii.PushId(record.RetainerId.ToString());
            if (!record.Available)
            {
                ImGui.TextDisabled($"      {record.Name} · inactive");
                ImGui.SameLine(gilColumn); ImGui.TextDisabled("—");
                ImGui.SameLine(sellingColumn); ImGui.TextDisabled("—");
                continue;
            }
            if (expandAll || row.MatchedItem) open.Add(record.RetainerId);
            if (collapseAll) open.Remove(record.RetainerId);
            ImGui.SetNextItemOpen(open.Contains(record.RetainerId), ImGuiCond.Always);
            var expanded = ImGui.TreeNodeEx("##node", ImGuiTreeNodeFlags.SpanFullWidth, record.Name);
            if (ImGui.IsItemClicked()) { if (!open.Remove(record.RetainerId)) open.Add(record.RetainerId); }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(record.ListingsObservedAt is { } seen
                    ? $"Listings observed {Age(seen)} ({seen.ToLocalTime():yyyy-MM-dd HH:mm})."
                    : "Never observed: open this retainer's market or run Sell All.");
            ImGui.SameLine(gilColumn); ImGui.Text(record.Gil.ToString("N0"));
            ImGui.SameLine(sellingColumn);
            var observed = record.ListingsObservedAt != null;
            ImGui.ProgressBar(observed ? record.Listings.Length / 20f : 0f, new Vector2(140 * scale, ImGui.GetTextLineHeight()),
                observed ? $"{record.Listings.Length} / 20" : "? / 20");
            // The game's own count lags after our listings (D-035); show it when it differs.
            if (observed && record.NativeCount != record.Listings.Length)
            { ImGui.SameLine(); ImGui.TextDisabled($"(game: {record.NativeCount})"); }
            if (!expanded) continue;
            if (!observed) ImGui.TextDisabled("Never observed: open this retainer's market or run Sell All.");
            else if (record.Listings.Length == 0) ImGui.TextDisabled("Nothing listed.");
            else Table($"listings{record.RetainerId}", ["Item", "Qty", "Price", "Market", "Min", "Set"],
                ListingRows(record, ownNames, false), row.MatchedItem ? retainerFilter : "", scroll: false);
            ImGui.TreePop();
        }
    }

    private IEnumerable<Row> ListingRows(RetainerRecord record, IReadOnlySet<string> ownNames, bool flat)
    {
        var entries = plugin.Settings.EffectiveSellList(plugin.CurrentCharacter?.ContentId ?? 0);
        foreach (var l in record.Listings.OrderBy(l => l.Slot))
        {
            var quality = l.Hq ? ItemQuality.HqOnly : ItemQuality.NqOnly;
            var entry = entries.FirstOrDefault(i => i.ItemId == l.ItemId && i.Quality == quality) ??
                        entries.FirstOrDefault(i => i.ItemId == l.ItemId && i.Quality == ItemQuality.Any);
            var market = MarketCell(l, entry?.MinPrice, ownNames);
            plugin.Configuration.ListingStamps.TryGetValue($"{record.RetainerId}:{l.Slot}", out var stamp);
            DateTimeOffset? setAt = stamp != null && stamp.ItemId == l.ItemId && stamp.Hq == l.Hq &&
                stamp.Quantity == l.Quantity && stamp.Price == l.UnitPrice ? stamp.At : null;
            var set = new Cell(setAt is { } at ? Short(at) : "—", setAt,
                Tooltip: setAt is { } t ? $"Listed or repriced by AutoTataru {Age(t)}." : "Not set by AutoTataru.");
            var name = l.Hq ? l.Name + " HQ" : l.Name;
            yield return flat
                ? new Row(l.ItemId, l.Hq, [name, record.Name, l.Quantity, l.UnitPrice, market, entry?.MinPrice, set])
                : new Row(l.ItemId, l.Hq, [name, l.Quantity, l.UnitPrice, market, entry?.MinPrice, set]);
        }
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
        HistoryNotice();
        Filter(2);
        ImGui.SameLine(); ImGui.Checkbox("Group by item", ref groupHistory);
        var sales = FilterSales(0).Where(s => filters[2].Length == 0 ||
            $"{s.Name} {s.ItemId} {(s.Hq ? "HQ" : "NQ")} {s.Retainer ?? "Unknown"} {s.Source} {s.World} {s.Buyer}"
                .Contains(filters[2], StringComparison.OrdinalIgnoreCase)).OrderByDescending(s => s.Time).ToArray();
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
            rows, "", bottomSpace: ImGui.GetFrameHeightWithSpacing(), widths: [200, 30, 45, 85, 100, 135, 110, 125]);
        ImGui.TextDisabled($"{sales.Sum(s => (long)s.Quantity):N0} items sold across all retainers worth {sales.Sum(s => s.NetTotal):N0} gil (after fees; current filters).");
    }

    private void HistoryNotice()
    {
        ImGui.TextWrapped("Amounts are after fees. Window = actual sale time and buyer (hover When); Confirmed = notice receipt; Inferred = detection from listings and gil. History is collected during Sell All and AutoRetainer visits.");
        if (plugin.Observations.Roster.Taxes is not { } tax || tax.ValidUntil <= DateTimeOffset.UtcNow)
            ImGui.TextDisabled("Inference needs current taxes: view market tax rates at a retainer vocate on your home world, then visit retainers.");
        if (plugin.Observations.History.Error is { } error) ImGui.TextWrapped(error);
    }

    private void Filter(int index)
    {
        ImGui.SetNextItemWidth(340);
        ImGui.InputTextWithHint($"##filter{index}", "Filter name, retainer, quality or item ID", ref filters[index], 128);
    }

    private IEnumerable<SaleRecord> FilterSales(int index)
    {
        ImGui.SetNextItemWidth(160);
        ImGui.InputTextWithHint($"##from{index}", "From yyyy-MM-dd", ref fromDates[index], 10);
        ImGui.SameLine(); ImGui.SetNextItemWidth(160);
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
        float bottomSpace = 0, float[]? widths = null)
    {
        var rows = source.Where(r => filter.Length == 0 || r.ItemId.ToString().Contains(filter) ||
            r.Cells.Any(c => c?.ToString()?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)).ToList();
        if (scroll) ImGui.TextDisabled($"{rows.Count} rows. Click column headers to sort; right-click an item name for actions.");
        // Nested tables (inside an expanded retainer) size to their rows instead of scrolling.
        var flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.Resizable |
            ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.Sortable;
        if (scroll) flags |= ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX;
        using var table = ImRaii.Table(id, columns.Length + 1, flags,
            new Vector2(0, bottomSpace > 0 ? Math.Max(60, ImGui.GetContentRegionAvail().Y - bottomSpace) : 0));
        if (!table.Success) return;
        if (scroll) ImGui.TableSetupScrollFreeze(2, 1);
        ImGui.TableSetupColumn("Icon", ImGuiTableColumnFlags.NoSort | ImGuiTableColumnFlags.WidthFixed, 28);
        for (var i = 0; i < columns.Length; i++) ImGui.TableSetupColumn(columns[i], ImGuiTableColumnFlags.WidthFixed,
            widths != null ? widths[i] * ImGuiHelpers.GlobalScale : i == 0 ? 220 : 140);
        ImGui.TableHeadersRow();
        var sort = ImGui.TableGetSortSpecs();
        if (!sort.IsNull && sort.SpecsCount > 0)
        {
            var column = sort.Specs.ColumnIndex - 1;
            var descending = sort.Specs.SortDirection == ImGuiSortDirection.Descending;
            if (column >= 0 && column < columns.Length)
                rows.Sort((a, b) => descending ? Compare(b.Cells[column], a.Cells[column]) : Compare(a.Cells[column], b.Cells[column]));
            sort.SpecsDirty = false;
        }
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            using var rowId = ImRaii.PushId(row.Key ?? index.ToString());
            ImGui.TableNextRow(); ImGui.TableNextColumn();
            if (plugin.Items.Get(row.ItemId) is { } info)
            {
                var lookup = new GameIconLookup(info.Icon, row.Hq);
                var texture = Plugin.TextureProvider.GetFromGameIcon(lookup).GetWrapOrDefault();
                if (texture != null) ImGui.Image(texture.Handle, new Vector2(24, 24));
            }
            for (var column = 0; column < row.Cells.Length; column++)
            {
                ImGui.TableNextColumn();
                if (column == 0)
                {
                    ImGui.Selectable(Format(row.Cells[column]));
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
                    else ImGui.Text(cell.Text);
                    if (cell.Tooltip != null && ImGui.IsItemHovered()) ImGui.SetTooltip(cell.Tooltip);
                }
                else ImGui.Text(Format(row.Cells[column]));
            }
        }
    }

    internal static int Compare(object? a, object? b) => a == null ? (b == null ? 0 : -1) : b == null ? 1 :
        a is string text ? StringComparer.OrdinalIgnoreCase.Compare(text, b.ToString()) : ((IComparable)a).CompareTo(b);
    private static string Format(object? value) => value switch
    {
        null => "—", DateTimeOffset time => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
        decimal number => number.ToString("N2"), _ => value.ToString() ?? "—",
    };
    private static DateTimeOffset? UploadTime(long? milliseconds) => milliseconds is > 0 and <= 253402300799999
        ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds.Value) : null;
}
