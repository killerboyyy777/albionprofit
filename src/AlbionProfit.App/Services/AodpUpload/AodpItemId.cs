using System.Globalization;

namespace AlbionProfit.App.Services.AodpUpload;

/// <summary>
/// Splits an Albion item id into its base group id and enchantment suffix.
/// AODP stores both: ItemTypeId keeps the @N suffix, ItemGroupTypeId is the
/// unenchanted base id, and EnchantmentLevel is N. An absent or malformed
/// suffix means enchantment 0. The official client declares EnchantmentLevel
/// as an int. We still reject levels above byte.MaxValue as malformed ingest
/// input, so a corrupt suffix is never published.
/// </summary>
internal static class AodpItemId
{
    /// <summary>True when the level is non-negative and at most byte.MaxValue.</summary>
    public static bool IsValidLevel(int level) => level >= 0 && level <= byte.MaxValue;

    public static (string BaseId, int EnchantmentLevel) Split(string? itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return ("", 0);
        var at = itemId.LastIndexOf('@');
        if (at <= 0 || at == itemId.Length - 1) return (itemId, 0);
        if (!int.TryParse(itemId.AsSpan(at + 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var level)
            || level < 0)
            return (itemId, 0);
        return (itemId[..at], level);
    }
}
