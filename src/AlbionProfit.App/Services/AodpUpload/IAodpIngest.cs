namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Transport seam for AODP ingest. The uploader only ever hands this a JSON body
/// built from market fields; no character, wallet, storage, loot or session data
/// crosses this boundary.
/// </summary>
public interface IAodpIngest
{
    Task PublishAsync(string topic, string json, CancellationToken cancellationToken = default);
}

/// <summary>Public ingest topics documented at albion-online-data.com/developer.</summary>
public static class AodpIngestTopics
{
    public const string MarketOrders = "marketorders.ingest";
}
