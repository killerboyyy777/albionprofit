using System.Text.Json.Serialization;

namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Payload shape for <c>marketorders.ingest</c>, from
/// github.com/ao-data/albiondata-client/lib (lib/market.go).
/// Deliberately market-only: there is no field here for a character, player id,
/// wallet, storage, loot, journal entry or session.
/// </summary>
public sealed class MarketOrderUpload
{
    [JsonPropertyName("Orders")]
    public List<MarketOrderEntry> Orders { get; set; } = [];
}

/// <summary>One AODP market order. "offer" is a sell order; "request" is a buy order.</summary>
public sealed class MarketOrderEntry
{
    [JsonPropertyName("Id")]
    public long Id { get; set; }

    [JsonPropertyName("ItemTypeId")]
    public string ItemTypeId { get; set; } = "";

    [JsonPropertyName("ItemGroupTypeId")]
    public string ItemGroupTypeId { get; set; } = "";

    /// <summary>Numeric AODP location id as a string (e.g. Bridgewatch = "2004"), not a city name.</summary>
    [JsonPropertyName("LocationId")]
    public string LocationId { get; set; } = "";

    [JsonPropertyName("QualityLevel")]
    public int QualityLevel { get; set; }

    [JsonPropertyName("EnchantmentLevel")]
    public int EnchantmentLevel { get; set; }

    [JsonPropertyName("UnitPriceSilver")]
    public long UnitPriceSilver { get; set; }

    [JsonPropertyName("Amount")]
    public long Amount { get; set; }

    [JsonPropertyName("AuctionType")]
    public string AuctionType { get; set; } = "";

    [JsonPropertyName("Expires")]
    public string Expires { get; set; } = "";
}
