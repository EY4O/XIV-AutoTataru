using System.Text.Json.Serialization;

namespace MarketPilot.Core.Services.Universalis;

// Wire fields verified against https://docs.universalis.app/api/schema/v2.
public sealed record MarketListing(
    [property: JsonRequired] int PricePerUnit,
    [property: JsonRequired] int Quantity,
    [property: JsonRequired] bool Hq,
    string? RetainerID = null, int? WorldID = null, string? RetainerName = null);

public sealed record MarketSale(
    [property: JsonRequired] int PricePerUnit,
    [property: JsonRequired] int Quantity,
    [property: JsonRequired] bool Hq,
    [property: JsonRequired] long Timestamp);

public sealed record MarketData
{
    [JsonRequired] public uint ItemID { get; init; }
    [JsonRequired] public long LastUploadTime { get; init; }
    public MarketListing[]? Listings { get; init; }
    public MarketSale[]? RecentHistory { get; init; }
}

public sealed record MarketSnapshot(string World, DateTimeOffset FetchedAt, MarketData Data);
