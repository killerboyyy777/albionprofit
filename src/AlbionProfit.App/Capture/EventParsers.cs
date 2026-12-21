using System.Globalization;

namespace AlbionProfit.App.Capture;

/// <summary>
/// Trade/mail parsing adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
/// Network/Operations/Responses/ReadMailResponse.cs and GetMailInfosResponse.cs, GPL-3.0.
/// The mail body layout QUANTITY|ITEM|TOTAL_PRICE|UNIT_PRICE is preserved; SAP-style arrays
/// are accepted for mail lists.
/// </summary>
public static class TradeEventParser
{
    private const long MaxMailSilver = 10_000_000_000L;

    public static TradeEvent? ParseMailBody(string body, string character, string session,
        DateTimeOffset timestamp, string mailId, string kind = "mail")
    {
        var parts = body.Split('|');
        if (parts.Length < 2) return null;
        if (!long.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var quantity)
            || quantity <= 0) return null;
        var itemId = parts[1].Trim();
        if (itemId.Length == 0) return null;
        var total = parts.Length > 2 && long.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture,
            out var parsedTotal) ? parsedTotal : 0;
        var unit = parts.Length > 3 && long.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture,
            out var parsedUnit) ? parsedUnit : total / quantity;
        // Mail prices are silver amounts: reject junk and wrap-prone extremes before
        // they reach the journal and trade summaries.
        if (total <= 0 || unit <= 0 || total > MaxMailSilver || unit > MaxMailSilver) return null;

        return new TradeEvent(character, session, timestamp, kind, itemId, quantity, unit, 0, mailId);
    }

    /// <summary>Mail-infos type strings decide the trade direction; unknown stays neutral.</summary>
    public static string MailKind(string? mailType)
    {
        if (string.IsNullOrWhiteSpace(mailType)) return "mail";
        var type = mailType.ToLowerInvariant();
        if (type.Contains("purchase") || type.Contains("buy")) return "purchase";
        if (type.Contains("sale") || type.Contains("sell")) return "sale";
        return "mail";
    }

    public static IReadOnlyList<(long MailId, string Subject, string Type, DateTimeOffset Timestamp)> ParseMailInfos(
        IReadOnlyDictionary<byte, object> parameters)
    {
        var ids = AsLongArray(parameters.GetValueOrDefault<byte, object>(3));
        var subjects = parameters.GetValueOrDefault<byte, object>(7) as string[] ?? [];
        var types = parameters.GetValueOrDefault<byte, object>(11) as string[] ?? [];
        var stamps = AsLongArray(parameters.GetValueOrDefault<byte, object>(12));
        var count = new[] { ids.Length, subjects.Length, types.Length, stamps.Length }.Min();
        var result = new List<(long MailId, string Subject, string Type, DateTimeOffset Timestamp)>();
        for (var index = 0; index < count; index++)
        {
            // One malformed timestamp must not drop the whole mail-info batch.
            var stamp = stamps[index];
            if (stamp < -62_135_596_800_000L || stamp > 253_402_300_799_999L) continue;
            result.Add((ids[index], subjects[index], types[index],
                DateTimeOffset.FromUnixTimeMilliseconds(stamp)));
        }
        return result;
    }

    private static long[] AsLongArray(object? value) => value switch
    {
        long[] array => array,
        int[] array => Array.ConvertAll(array, item => (long)item),
        _ => []
    };
}

/// <summary>
/// Loot parsing adapted from Statistics Analysis GrabbedLootEvent.cs, GPL-3.0, with the
/// ao-loot-logger identity fields (looter/victim guild, alliance, name) added as optional keys.
/// </summary>
public static class LootEventParser
{
    public static LootEvent? Parse(IReadOnlyDictionary<byte, object> parameters, string character,
        string session, DateTimeOffset timestamp, Func<string, double>? valueOf = null)
    {
        var victim = Text(parameters, 1);
        var looter = Text(parameters, 2);
        var itemId = Text(parameters, 4);
        if (looter.Length == 0 || itemId.Length == 0) return null;
        // Default only when the key is absent; an invalid present value is junk.
        var quantity = 1L;
        if (parameters.TryGetValue(5, out var rawQuantity)
            && (!long.TryParse(Convert.ToString(rawQuantity, CultureInfo.InvariantCulture),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out quantity)
                || quantity <= 0))
            return null;

        return new LootEvent(
            character, session, timestamp, itemId, quantity,
            looter, Text(parameters, 20), Text(parameters, 21),
            victim, Text(parameters, 22), Text(parameters, 23),
            bool.TryParse(Text(parameters, 24), out var group) && group,
            valueOf?.Invoke(itemId) * quantity ?? 0);
    }

    /// <summary>Includes the value bucket so a material price change yields a new event.</summary>
    public static string Fingerprint(LootEvent loot) =>
        $"{loot.LooterName}|{loot.VictimName}|{loot.ItemId}|{loot.Quantity}|{loot.Value}";

    private static string Text(IReadOnlyDictionary<byte, object> parameters, byte key) =>
        parameters.TryGetValue(key, out var raw) ? ValueText.Decode(raw) : "";

    private static long Number(IReadOnlyDictionary<byte, object> parameters, byte key) =>
        parameters.TryGetValue(key, out var raw)
        && long.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
            NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value : 0;
}
