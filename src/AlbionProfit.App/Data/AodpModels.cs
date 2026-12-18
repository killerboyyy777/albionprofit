using System.Text.Json.Serialization;

namespace AlbionProfit.App.Data;

public sealed record AodpPrice
{
    [JsonPropertyName("item_id")]
    public string ItemId { get; init; } = "";

    [JsonPropertyName("city")]
    public string City { get; init; } = "";

    [JsonPropertyName("quality")]
    public int Quality { get; init; }

    [JsonPropertyName("sell_price_min")]
    public long SellPriceMin { get; init; }

    [JsonPropertyName("sell_price_min_date")]
    public string SellPriceMinDate { get; init; } = "";

    [JsonPropertyName("buy_price_max")]
    public long BuyPriceMax { get; init; }

    [JsonPropertyName("buy_price_max_date")]
    public string BuyPriceMaxDate { get; init; } = "";
}

public sealed record AodpOrder
{
    [JsonPropertyName("price")]
    public long Price { get; init; }

    [JsonPropertyName("amount")]
    public long Amount { get; init; }

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; init; } = "";
}

public sealed record AodpOrderbook
{
    [JsonPropertyName("item_id")]
    public string ItemId { get; init; } = "";

    [JsonPropertyName("city")]
    public string City { get; init; } = "";

    [JsonPropertyName("quality")]
    public int Quality { get; init; }

    [JsonPropertyName("sell")]
    public List<AodpOrder>? Sell { get; init; }

    [JsonPropertyName("buy")]
    public List<AodpOrder>? Buy { get; init; }
}

public sealed record AodpHistoryPoint
{
    [JsonPropertyName("item_count")]
    public long ItemCount { get; init; }

    [JsonPropertyName("avg_price")]
    public double AvgPrice { get; init; }

    [JsonPropertyName("timestamp")]
    public string Timestamp { get; init; } = "";
}

public sealed record AodpHistoryBlock
{
    [JsonPropertyName("location")]
    public string Location { get; init; } = "";

    [JsonPropertyName("item_id")]
    public string ItemId { get; init; } = "";

    [JsonPropertyName("quality")]
    public int Quality { get; init; }

    [JsonPropertyName("data")]
    public List<AodpHistoryPoint>? Data { get; init; }
}

/// <summary>Query parameters shared by the stats endpoints. Values are encoded by ToQueryString.</summary>
public sealed record AodpQuery
{
    public IReadOnlyList<string> Locations { get; init; } = [];

    public IReadOnlyList<int> Qualities { get; init; } = [];

    public string? Date { get; init; }

    public string? EndDate { get; init; }

    public string? TimeScale { get; init; }

    public int? Count { get; init; }

    public static AodpQuery FromOptions(AodpOptions options) =>
        new() { Locations = options.Locations, Qualities = options.Qualities };

    public string ToQueryString()
    {
        var parts = new List<string>();
        if (Locations.Count > 0)
            parts.Add("locations=" + string.Join(",", Locations.Select(Uri.EscapeDataString)));
        if (Qualities.Count > 0)
            parts.Add("qualities=" + string.Join(",", Qualities));
        if (!string.IsNullOrWhiteSpace(Date))
            parts.Add("date=" + Uri.EscapeDataString(Date));
        if (!string.IsNullOrWhiteSpace(EndDate))
            parts.Add("end_date=" + Uri.EscapeDataString(EndDate));
        if (!string.IsNullOrWhiteSpace(TimeScale))
            parts.Add("time-scale=" + Uri.EscapeDataString(TimeScale));
        if (Count is > 0)
            parts.Add("count=" + Count.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return string.Join("&", parts);
    }
}
