using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Calc;

public sealed record DoabilityVerdict(bool Allowed, IReadOnlyList<string> Reasons);

/// <summary>One switch per criterion, persisted per character. All default off.</summary>
public sealed class DoabilityFilters
{
    public bool Master { get; set; }

    public bool Affordability { get; set; }

    public bool CraftMastery { get; set; }

    public bool RefineMastery { get; set; }

    public bool MaterialsVsMoney { get; set; }

    public bool CarryWeight { get; set; }

    public bool IslandSize { get; set; }

    public bool LaborerSlots { get; set; }

    public static DoabilityFilters All() => new()
    {
        Master = true, Affordability = true, CraftMastery = true, RefineMastery = true,
        MaterialsVsMoney = true, CarryWeight = true, IslandSize = true, LaborerSlots = true
    };
}

/// <summary>Applies exactly the enabled per-character criteria to an opportunity.</summary>
public sealed class DoabilityService
{
    private readonly Func<string, (int Tier, int Enchantment, string Category)>? _itemInfo;

    public DoabilityService(Func<string, (int Tier, int Enchantment, string Category)>? itemInfo = null) =>
        _itemInfo = itemInfo;

    public DoabilityVerdict Evaluate(
        Opportunity opportunity,
        CharacterProfile profile,
        DoabilityFilters? filters = null)
    {
        filters ??= profile.OnlyAffordable
            ? new DoabilityFilters { Master = true, Affordability = true }
            : new DoabilityFilters();
        if (!filters.Master) return new DoabilityVerdict(true, []);

        var reasons = new List<string>();
        var info = (_itemInfo ?? (_ => (0, 0, "misc")))(opportunity.ItemId);
        // The lookup already supplies the profile group; mapping again would collapse
        // group names such as "weapons" into the fallback group.
        var category = info.Category;
        var tierBlocked = info.Tier > profile.TierCaps.GetValueOrDefault(category, 8)
                          || info.Enchantment > profile.EnchantCaps.GetValueOrDefault(category, 3);
        if (filters.CraftMastery && opportunity.Module == "Crafting" && tierBlocked)
            reasons.Add("Craft mastery missing");
        if (filters.RefineMastery && opportunity.Module == "Refining" && tierBlocked)
            reasons.Add("Refining mastery missing");

        var materials = opportunity.RequiredMaterials ?? [];
        var covered = materials.Count > 0 && materials.All(id => profile.MaterialsOnHand.GetValueOrDefault(id) > 0);
        var quantities = opportunity.RequiredMaterialQuantities;
        var materialsCover = quantities is { Count: > 0 }
            ? quantities.All(entry => profile.MaterialsOnHand.GetValueOrDefault(entry.Key) >= entry.Value)
            : covered;
        if (filters.Affordability && opportunity.RequiredSilver > profile.WalletSilver && !materialsCover)
            reasons.Add("Not affordable");
        var hasMaterialRequirement = materials.Count > 0 || quantities is { Count: > 0 };
        if (filters.MaterialsVsMoney && hasMaterialRequirement && !materialsCover
            && opportunity.RequiredSilver > profile.WalletSilver)
            reasons.Add("No materials or money");
        if (filters.CarryWeight && opportunity.RequiredWeight > profile.CarryWeight)
            reasons.Add("Above carry weight");
        if (filters.IslandSize && opportunity.RequiredIslandSize > profile.IslandSize)
            reasons.Add("Island too small");
        if (filters.LaborerSlots && opportunity.RequiredLaborerSlots > profile.LaborerCounts.Values.Sum())
            reasons.Add("No labourer slot");

        return new DoabilityVerdict(reasons.Count == 0, reasons);
    }
}
