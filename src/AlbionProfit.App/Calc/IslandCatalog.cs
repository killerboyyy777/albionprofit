namespace AlbionProfit.App.Calc;

/// <summary>A farming plot or pasture. Constants follow the albion-craft-profit model.</summary>
public sealed record IslandActivity(
    string Id,
    string OutputId,
    bool IsPasture,
    int Tier,
    double BaseYield,
    double CyclesPerDay,
    double CycleHours,
    double YieldBonusPerSpec,
    double SeedReturn,
    double WateredSeedBonus,
    double FeedCost,
    bool IsMount,
    double PlantingBonus,
    string BonusCity);

public static class IslandCatalog
{
    /// <summary>
    /// Base seed return per planted seed by tier, from the Albion wiki (the rounded percentages
    /// written as exact fractions): T1 0%, T2 1/3, T3 60%, T4 11/15, T5 80%, T6 13/15,
    /// T7 41/45, T8 14/15. T1 carrot is deliberately 0 - watering is the only way to get
    /// carrot seeds back.
    /// </summary>
    private static readonly double[] SeedReturnsByTier =
        [0d, 1d / 3, 0.60, 11d / 15, 0.80, 13d / 15, 41d / 45, 14d / 15];

    /// <summary>
    /// Extra seed return from watering (focus) by tier: the wiki-verified watered TOTAL minus
    /// the base - T1 200%, T2 167%, T3 140%, T4 127%, T5 120%, T6 113%, T7 109%, T8 107%.
    /// Written exactly: 4/3 = 1.3333, 8/15 = 0.5333, 4/15 = 0.2667, 8/45 = 0.1778,
    /// 2/15 = 0.1333. Wheat therefore totals 0.60 + 0.80 = 1.40 and potato 13/15 + 4/15 = 1.13.
    /// Watering never changes crop yield.
    /// </summary>
    private static readonly double[] WateredSeedBonusesByTier =
        [2d, 4d / 3, 0.80, 8d / 15, 0.40, 4d / 15, 8d / 45, 2d / 15];

    private static IslandActivity Plot(string seed, string output, int tier, string bonusCity) =>
        new(seed, output, false, tier, 4.5, 24d / 22d, 22, 0.02,
            SeedReturnsByTier[tier - 1], WateredSeedBonusesByTier[tier - 1], 0, false, 0.10, bonusCity);

    private static IslandActivity Animal(string baby, string grown, int tier, double feed, bool mount) =>
        new(baby, grown, true, tier, 9, 24d / (mount ? 44d : 22d), mount ? 44 : 22,
            0.01, 0, 0, feed, mount, 0, "");

    /// <summary>Bonus cities are the Royal City whose local production bonus covers the crop or herb.</summary>
    public static readonly IReadOnlyList<IslandActivity> Activities =
    [
        Plot("T1_FARM_CARROT_SEED", "T1_CARROT", 1, "Lymhurst"),
        Plot("T2_FARM_BEAN_SEED", "T2_BEAN", 2, "Bridgewatch"),
        Plot("T3_FARM_WHEAT_SEED", "T3_WHEAT", 3, "Martlock"),
        Plot("T4_FARM_TURNIP_SEED", "T4_TURNIP", 4, "Fort Sterling"),
        Plot("T5_FARM_CABBAGE_SEED", "T5_CABBAGE", 5, "Thetford"),
        Plot("T6_FARM_POTATO_SEED", "T6_POTATO", 6, "Martlock"),
        Plot("T7_FARM_CORN_SEED", "T7_CORN", 7, "Bridgewatch"),
        Plot("T8_FARM_PUMPKIN_SEED", "T8_PUMPKIN", 8, "Lymhurst"),
        Plot("T2_FARM_AGARIC_SEED", "T2_AGARIC", 2, "Thetford"),
        Plot("T3_FARM_COMFREY_SEED", "T3_COMFREY", 3, "Caerleon"),
        Plot("T4_FARM_BURDOCK_SEED", "T4_BURDOCK", 4, "Lymhurst"),
        Plot("T5_FARM_TEASEL_SEED", "T5_TEASEL", 5, "Bridgewatch"),
        Plot("T6_FARM_FOXGLOVE_SEED", "T6_FOXGLOVE", 6, "Martlock"),
        Plot("T7_FARM_MULLEIN_SEED", "T7_MULLEIN", 7, "Thetford"),
        Plot("T8_FARM_YARROW_SEED", "T8_YARROW", 8, "Fort Sterling"),
        Animal("T3_FARM_OX_BABY", "T3_FARM_OX_GROWN", 3, 300, false),
        Animal("T4_FARM_OX_BABY", "T4_FARM_OX_GROWN", 4, 500, false),
        Animal("T5_FARM_OX_BABY", "T5_FARM_OX_GROWN", 5, 800, false),
        Animal("T6_FARM_OX_BABY", "T6_FARM_OX_GROWN", 6, 1300, false),
        Animal("T7_FARM_OX_BABY", "T7_FARM_OX_GROWN", 7, 2100, false),
        Animal("T8_FARM_OX_BABY", "T8_FARM_OX_GROWN", 8, 3400, false),
        Animal("T3_FARM_HORSE_BABY", "T3_FARM_HORSE_GROWN", 3, 400, true),
        Animal("T4_FARM_HORSE_BABY", "T4_FARM_HORSE_GROWN", 4, 650, true),
        Animal("T5_FARM_HORSE_BABY", "T5_FARM_HORSE_GROWN", 5, 1000, true),
        Animal("T6_FARM_HORSE_BABY", "T6_FARM_HORSE_GROWN", 6, 1700, true),
        Animal("T7_FARM_HORSE_BABY", "T7_FARM_HORSE_GROWN", 7, 2700, true),
        Animal("T8_FARM_HORSE_BABY", "T8_FARM_HORSE_GROWN", 8, 4400, true)
    ];

    public static IslandActivity? Find(string id) =>
        Activities.FirstOrDefault(activity => string.Equals(activity.Id, id, StringComparison.Ordinal));
}
