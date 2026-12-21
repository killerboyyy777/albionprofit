namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Numeric AODP location ids, from the documented world metadata
/// (ao-bin-dumps formatted/world.json) and listed on albion-online-data.com/api.
/// AODP's ingest expects the numeric id as a string, not the display city name.
/// Only known cities are uploaded; unknown or renamed locations are skipped.
/// </summary>
public static class AodpLocations
{
    private static readonly IReadOnlyDictionary<string, ushort> ByName =
        new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["Black Market"] = 3003,
            ["Bridgewatch"] = 2004,
            ["Brecilien"] = 5003,
            ["Caerleon"] = 3005,
            ["Fort Sterling"] = 4002,
            ["Lymhurst"] = 1002,
            ["Martlock"] = 3008,
            ["Thetford"] = 7
        };

    public static bool TryGetLocationId(string? city, out ushort id)
    {
        id = 0;
        if (string.IsNullOrWhiteSpace(city)) return false;
        return ByName.TryGetValue(city.Trim(), out id);
    }
}
