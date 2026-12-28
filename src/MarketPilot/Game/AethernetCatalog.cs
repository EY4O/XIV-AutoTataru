using System.Collections.Generic;
using Lumina.Excel.Sheets;
using MarketPilot.Core.Shops;

namespace MarketPilot.Game;

/// <summary>
/// Where every aetheryte and aethernet shard stands, from the installed game data (M20c stop 2, D-129). Read-only.
/// <para>
/// Read on 2026-11-28 with a scratch tool: the Aetheryte sheet has 108 main aetherytes and 121 shards, and its Level
/// column does not point at Level rows for them. The positions are map markers: type 3 keyed by the Aetheryte row for
/// a main aetheryte, type 4 keyed by the shard's AethernetName place name. A marker has no height, so a position is
/// flat. Checked against Solution Nine: the plaza at (0, 0), Nexus Arcade at (-160, 22).
/// </para>
/// </summary>
public sealed class AethernetCatalog
{
    private const byte MainMarker = 3, ShardMarker = 4;

    private IReadOnlyList<AethernetPoint>? points;

    /// <summary>Built the first time it is asked for: about 240 aetheryte rows and the map markers.</summary>
    public IReadOnlyList<AethernetPoint> Points => points ??= Build();

    private static List<AethernetPoint> Build()
    {
        var data = Plugin.DataManager;
        var markers = data.GetSubrowExcelSheet<MapMarker>();
        var positions = new Dictionary<(uint Territory, byte Type, uint Key), (float X, float Z)>();
        foreach (var map in data.GetExcelSheet<Map>())
        {
            var territory = map.TerritoryType.RowId;
            if (territory == 0 || map.SizeFactor == 0 || map.MapMarkerRange == 0 || !markers.TryGetRow(map.MapMarkerRange, out var rows))
                continue;
            // A marker is in map pixels around 1024; the map's scale and offset turn it into world coordinates.
            var scale = map.SizeFactor / 100f;
            foreach (var marker in rows)
                if (marker.DataType is MainMarker or ShardMarker)
                    positions.TryAdd((territory, marker.DataType, marker.DataKey.RowId),
                        ((marker.X - 1024f) / scale - map.OffsetX, (marker.Y - 1024f) / scale - map.OffsetY));
        }

        var result = new List<AethernetPoint>();
        foreach (var row in data.GetExcelSheet<Aetheryte>())
        {
            var territory = row.Territory.RowId;
            // Invisible rows are the gates out of a city and other special exits, not places to arrive at.
            if (territory == 0 || row.Invisible) continue;
            if (row.IsAetheryte)
            {
                if (!positions.TryGetValue((territory, MainMarker, row.RowId), out var at)) continue;
                var name = row.PlaceName.ValueNullable?.Name.ExtractText();
                result.Add(new(row.RowId, true, row.AethernetGroup, territory, at.X, at.Z, name is { Length: > 0 } ? name : $"aetheryte {row.RowId}"));
            }
            else if (row.AethernetGroup != 0)
            {
                if (!positions.TryGetValue((territory, ShardMarker, row.AethernetName.RowId), out var at)) continue;
                var name = row.AethernetName.ValueNullable?.Name.ExtractText();
                result.Add(new(row.RowId, false, row.AethernetGroup, territory, at.X, at.Z, name is { Length: > 0 } ? name : $"aethernet shard {row.RowId}"));
            }
        }
        return result;
    }
}
