using AlbionProfit.App.Data;

namespace AlbionProfit.App.Profile;

/// <summary>Derives the hot-set ids from the character's caps and specializations.</summary>
public static class ProfileHotSet
{
    public static IReadOnlyList<string> Derive(ItemCatalog catalog, CharacterProfile profile, int limit = 250)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(profile);
        if (limit <= 0) return [];

        var hasSpecs = profile.SpecLevels.Count > 0;
        return catalog.Items.Values
            .Where(item =>
            {
                var category = item.Category ?? "misc";
                var tierCap = profile.TierCaps.GetValueOrDefault(category, 8);
                var enchantCap = profile.EnchantCaps.GetValueOrDefault(category, 3);
                return item.Tier >= 4
                       && item.Tier <= tierCap
                       && item.Enchantment <= enchantCap
                       && (!hasSpecs || profile.SpecLevels.ContainsKey(category));
            })
            .OrderByDescending(item => profile.SpecLevels.GetValueOrDefault(item.Category ?? "misc", 0))
            .ThenByDescending(item => item.Tier)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .Take(limit)
            .Select(item => item.Id)
            .ToArray();
    }
}
