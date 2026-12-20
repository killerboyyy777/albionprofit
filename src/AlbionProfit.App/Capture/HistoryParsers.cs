using System.Globalization;

namespace AlbionProfit.App.Capture;

/// <summary>
/// Storage/inventory parsing adapted from Statistics Analysis (GPL-3.0:
/// AttachItemContainerEvent, InventoryPutItemEvent, InventoryDeleteItemEvent). Item id,
/// quantity and city are extension keys because SA's packets carry only object ids/slots.
/// </summary>
public static class StorageEventParser
{
    public static string ParseContainer(IReadOnlyDictionary<byte, object> parameters)
    {
        var container = Text(parameters, 1);
        if (container.Length == 0) container = Text(parameters, 2);
        if (container.Length == 0) container = Number(parameters, 0).ToString(CultureInfo.InvariantCulture);
        return container;
    }

    public static (string ItemId, long Quantity, string City)? ParseItemDelta(
        IReadOnlyDictionary<byte, object> parameters)
    {
        var itemId = Text(parameters, 4);
        var quantity = Number(parameters, 5);
        if (itemId.Length == 0 || quantity == 0) return null;
        return (itemId, quantity, Text(parameters, 6));
    }

    private static string Text(IReadOnlyDictionary<byte, object> parameters, byte key) =>
        parameters.TryGetValue(key, out var raw) ? ValueText.Decode(raw) : "";

    private static long Number(IReadOnlyDictionary<byte, object> parameters, byte key) =>
        parameters.TryGetValue(key, out var raw)
        && long.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
            NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value : 0;
}

/// <summary>Gathering parsing adapted from SA HarvestFinishedEvent.cs and NewSimpleItemEvent.cs (GPL-3.0).</summary>
public static class GatheringEventParser
{
    public static GatheringRecord? ParseHarvest(IReadOnlyDictionary<byte, object> parameters,
        string character, string session, DateTimeOffset timestamp, Func<string, double>? valueOf = null)
    {
        var rawItem = StorageEventParserText(parameters, 4);
        if (rawItem.Length == 0) return null;
        var quantity = Number(parameters, 5) + Number(parameters, 6) + Number(parameters, 7);
        if (quantity <= 0) quantity = 1;
        var tier = InferTier(rawItem);
        return new GatheringRecord(character, session, timestamp, rawItem, tier, InferEnchant(rawItem),
            quantity, StorageEventParserText(parameters, 9),
            valueOf?.Invoke(rawItem) * quantity ?? 0);
    }

    private static string StorageEventParserText(IReadOnlyDictionary<byte, object> parameters, byte key) =>
        parameters.TryGetValue(key, out var raw) ? ValueText.Decode(raw) : "";

    private static long Number(IReadOnlyDictionary<byte, object> parameters, byte key) =>
        parameters.TryGetValue(key, out var raw)
        && long.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
            NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value : 0;

    private static int InferTier(string id)
    {
        var index = id.IndexOf('T', StringComparison.Ordinal);
        return index >= 0 && index + 1 < id.Length && char.IsDigit(id[index + 1]) ? id[index + 1] - '0' : 0;
    }

    private static int InferEnchant(string id)
    {
        var at = id.IndexOf('@', StringComparison.Ordinal);
        return at >= 0 && at + 1 < id.Length && char.IsDigit(id[at + 1]) ? id[at + 1] - '0' : 0;
    }
}
