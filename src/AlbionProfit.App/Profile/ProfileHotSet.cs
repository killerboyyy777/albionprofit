using AlbionProfit.App.Data;

namespace AlbionProfit.App.Profile;

/// <summary>Derives the hot-set ids from the character's caps and specializations.</summary>
public static class ProfileHotSet
{
    private sealed record Candidate(string Id, int Spec, int Tier);

    public static IReadOnlyList<string> Derive(ItemCatalog catalog, CharacterProfile profile, int limit = 250)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(profile);
        if (limit <= 0) return [];

        // A saved zero spec is "not learned", not a learned level-zero specialization.
        var hasSpecs = profile.SpecLevels.Values.Any(level => level > 0);
        // Best-first ordering; keeping only `limit` entries avoids sorting the whole catalog.
        var comparer = Comparer<Candidate>.Create((left, right) =>
        {
            var order = right.Spec.CompareTo(left.Spec);
            if (order == 0) order = right.Tier.CompareTo(left.Tier);
            return order == 0 ? string.Compare(left.Id, right.Id, StringComparison.Ordinal) : order;
        });
        var top = new SortedSet<Candidate>(comparer);

        foreach (var item in catalog.Items.Values)
        {
            var category = ProfileCategories.For(item.Category, item.Id);
            var tierCap = profile.TierCaps.GetValueOrDefault(category, 8);
            var enchantCap = profile.EnchantCaps.GetValueOrDefault(category, 3);
            if (item.Tier < 4 || item.Tier > tierCap || item.Enchantment > enchantCap) continue;
            if (hasSpecs && !profile.SpecLevels.ContainsKey(category)) continue;

            top.Add(new Candidate(item.Id, profile.SpecLevels.GetValueOrDefault(category, 0), item.Tier));
            if (top.Count > limit && top.Max is { } worst) top.Remove(worst);
        }
        return top.Select(candidate => candidate.Id).ToArray();
    }
}
