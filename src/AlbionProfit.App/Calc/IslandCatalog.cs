namespace AlbionProfit.App.Calc;

/// <summary>
/// A farming plot, herb garden or pasture. Constants follow the Albion Online wiki
/// Island Farms table (Wild Blood/Abyssal rules). Kept as one record so the calculator
/// needs no category switch: <see cref="BonusCities"/> is a list because Dragon Teasel
/// and Firetouched Mullein each have two local-production-bonus cities.
/// </summary>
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
    string BonusCity,
    IReadOnlyList<string> BonusCities,
    bool IsHerb = false,
    bool IsLivestock = false,
    double OffspringYield = 0,
    /// <summary>Market item for the animal's product (eggs or milk); empty when it has none.</summary>
    string ProductItemId = "",
    /// <summary>Market item for the animal's butchered meat; empty for mounts.</summary>
    string MeatItemId = "");

public static class IslandCatalog
{
    /// <summary>Earthworms are the byproduct of every crop and herb harvest.</summary>
    public const string EarthwormItemId = "T1_WORM";

    /// <summary>Wiki: a 10% chance of one earthworm per harvested seed.</summary>
    public const double EarthwormPerSeed = 0.10;

    /// <summary>
    /// Europe-market fallback for one earthworm. Used to seed the price list in the view
    /// model; the calculator only books the byproduct when its price is actually known.
    /// </summary>
    public const long EarthwormPriceDefaultEurope = 400;

    /// <summary>Wiki: one harvested seed yields 3-6 crop (6-12 with Premium); 4.5 is the average.</summary>
    public const double ProducePerSeedMin = 3d;
    public const double ProducePerSeedMax = 6d;
    public const double ProducePerSeedAverage = 4.5d;
    public const double PremiumProduceMultiplier = 2d;

    /// <summary>A matching island gives +10% produce yield (crops, herbs or animal goods).</summary>
    public const double CityYieldBonus = 0.10d;

    /// <summary>
    /// Wiki: 9 animal products (milk, eggs) per 22 h. The old model booked these once per
    /// growth cycle (9 per 44 h), halving the real rate; callers scale by CycleHours / 22.
    /// </summary>
    public const double AnimalProductPerCycle = 9d;

    /// <summary>Period the 9-product animal rate is quoted against (wiki: 9 per 22 h).</summary>
    public const double AnimalProductHours = 22d;

    /// <summary>Wiki: butchering yield reduced to 18 meat per grown animal.</summary>
    public const double MeatPerAnimal = 18d;

    /// <summary>One pasture plot grows one animal per cycle; the 9 products are a SEPARATE sale.</summary>
    public const double GrownAnimalsPerCycle = 1d;

    /// <summary>
    /// Wiki mount growth hours by tier, T3 through T8: 44, 92, 140, 188, 236, 284.
    /// Only horses and oxen scale this way; farm animals share a fixed 44 h cycle.
    /// </summary>
    private static readonly double[] MountGrowthHoursByTier = [44d, 92d, 140d, 188d, 236d, 284d];

    /// <summary>Product item ids by tier (T3 hen eggs, T4 goat milk, T5 goose eggs, T6 sheep milk,
    /// T7 pigs have no product, T8 cow milk). Wiki farming-products ids.</summary>
    private static readonly string[] LivestockProductItems =
        ["T3_EGG", "T4_MILK", "T5_EGG", "T6_MILK", "", "T8_MILK"];

    /// <summary>
    /// Wiki: ALL farm animals (hen T3 through cow T8) grow in 44 h, or 22 h with Premium.
    /// The tier table applies to mounts (horses and oxen) only; it is NOT livestock growth.
    /// </summary>
    public const double AnimalGrowthHours = 44d;
    public const double PremiumAnimalGrowthHours = 22d;

    /// <summary>Wiki mount growth hours for a tier; Premium halves them.</summary>
    public static double GrowthHoursFor(int tier) =>
        tier >= 3 && tier <= 8 ? MountGrowthHoursByTier[tier - 3] : AnimalGrowthHours;

    public static double PremiumGrowthHoursFor(int tier) => GrowthHoursFor(tier) / 2d;

    /// <summary>Brecilien's island bonus covers every crop but no herb and no pasture.</summary>
    public const string BrecilienCity = "Brecilien";

    /// <summary>
    /// Base seed return per planted seed by tier, from the wiki Crops table (the rounded
    /// percentages written as exact fractions): T1 0%, T2 1/3, T3 60%, T4 11/15, T5 80%,
    /// T6 13/15, T7 41/45, T8 14/15. T1 carrot is deliberately 0 - watering is the only
    /// way to get carrot seeds back.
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

    /// <summary>Offspring yield TOTAL column for livestock (T3 chicken through T8 cow).</summary>
    private static readonly double[] LivestockOffspringByTier =
        [1.40, 1.2666, 1.20, 1.1334, 1.0889, 1.0666];

    /// <summary>Offspring yield TOTAL column for mount foals/calves (T3 through T8).</summary>
    private static readonly double[] MountOffspringByTier =
        [1.04, 1.0533, 1.0534, 1.0476, 1.0395, 1.0314];

    private static IslandActivity Plot(string seed, string output, int tier, string bonusCity,
        bool isHerb = false, string[]? herbBonusCities = null)
    {
        // Crops: Brecilien grants every crop its bonus; herbs never get Brecilien.
        var bonusCities = isHerb
            ? herbBonusCities ?? [bonusCity]
            : [BrecilienCity, bonusCity];
        return new IslandActivity(seed, output, false, tier, ProducePerSeedAverage, 24d / 22d, 22,
            0.02, SeedReturnsByTier[tier - 1], WateredSeedBonusesByTier[tier - 1], 0, false, CityYieldBonus,
            bonusCity, bonusCities, isHerb);
    }

    private static IslandActivity Livestock(string baby, string grown, int tier, double feed,
        string productBonusCity)
    {
        // Every farm animal grows in the same 44 h (22 h Premium) regardless of tier;
        // only mounts use the tier growth table.
        var hours = AnimalGrowthHours;
        return new IslandActivity(baby, grown, true, tier, GrownAnimalsPerCycle, 24d / hours, hours,
            0.01, 0, 0, feed, false, 0, "", [productBonusCity], false, true,
            LivestockOffspringByTier[tier - 3], LivestockProductItems[tier - 3], $"T{tier}_MEAT");
    }

    private static IslandActivity Mount(string baby, string grown, int tier, double feed)
    {
        // Horses and oxen are the only animals whose growth scales by tier.
        var hours = GrowthHoursFor(tier);
        return new IslandActivity(baby, grown, true, tier, GrownAnimalsPerCycle, 24d / hours, hours,
            0.01, 0, 0, feed, true, 0, "", [], false, false, MountOffspringByTier[tier - 3]);
    }

    /// <summary>
    /// Expected seeds returned per planted seed. min(1,p) keeps the replant and max(0,p-1)
    /// is the chance of a second seed, so the expectation is simply p; spelling it out keeps
    /// the wiki's ">100% gives a chance of a second seed" wording next to the math.
    /// </summary>
    public static double ExpectedSeedReturn(double p) => Math.Min(1d, p) + Math.Max(0d, p - 1d);

    /// <summary>Bonus cities are the Royal Cities whose local production bonus covers the plot.</summary>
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
        Plot("T2_FARM_AGARIC_SEED", "T2_AGARIC", 2, "Thetford", isHerb: true),
        Plot("T3_FARM_COMFREY_SEED", "T3_COMFREY", 3, "Caerleon", isHerb: true),
        Plot("T4_FARM_BURDOCK_SEED", "T4_BURDOCK", 4, "Lymhurst", isHerb: true),
        Plot("T5_FARM_TEASEL_SEED", "T5_TEASEL", 5, "Bridgewatch", isHerb: true,
            herbBonusCities: ["Bridgewatch", "Caerleon"]),
        Plot("T6_FARM_FOXGLOVE_SEED", "T6_FOXGLOVE", 6, "Martlock", isHerb: true),
        Plot("T7_FARM_MULLEIN_SEED", "T7_MULLEIN", 7, "Thetford", isHerb: true,
            herbBonusCities: ["Caerleon", "Thetford"]),
        Plot("T8_FARM_YARROW_SEED", "T8_YARROW", 8, "Fort Sterling", isHerb: true),
        Livestock("T3_FARM_CHICKEN_BABY", "T3_FARM_CHICKEN_GROWN", 3, 400, "Fort Sterling"),
        Livestock("T4_FARM_GOAT_BABY", "T4_FARM_GOAT_GROWN", 4, 650, "Bridgewatch"),
        Livestock("T5_FARM_GOOSE_BABY", "T5_FARM_GOOSE_GROWN", 5, 1000, "Lymhurst"),
        Livestock("T6_FARM_SHEEP_BABY", "T6_FARM_SHEEP_GROWN", 6, 1700, "Fort Sterling"),
        Livestock("T7_FARM_PIG_BABY", "T7_FARM_PIG_GROWN", 7, 2700, "Thetford"),
        Livestock("T8_FARM_COW_BABY", "T8_FARM_COW_GROWN", 8, 4400, "Martlock"),
        Mount("T3_FARM_OX_BABY", "T3_FARM_OX_GROWN", 3, 300),
        Mount("T4_FARM_OX_BABY", "T4_FARM_OX_GROWN", 4, 500),
        Mount("T5_FARM_OX_BABY", "T5_FARM_OX_GROWN", 5, 800),
        Mount("T6_FARM_OX_BABY", "T6_FARM_OX_GROWN", 6, 1300),
        Mount("T7_FARM_OX_BABY", "T7_FARM_OX_GROWN", 7, 2100),
        Mount("T8_FARM_OX_BABY", "T8_FARM_OX_GROWN", 8, 3400),
        Mount("T3_FARM_HORSE_BABY", "T3_FARM_HORSE_GROWN", 3, 400),
        Mount("T4_FARM_HORSE_BABY", "T4_FARM_HORSE_GROWN", 4, 650),
        Mount("T5_FARM_HORSE_BABY", "T5_FARM_HORSE_GROWN", 5, 1000),
        Mount("T6_FARM_HORSE_BABY", "T6_FARM_HORSE_GROWN", 6, 1700),
        Mount("T7_FARM_HORSE_BABY", "T7_FARM_HORSE_GROWN", 7, 2700),
        Mount("T8_FARM_HORSE_BABY", "T8_FARM_HORSE_GROWN", 8, 4400)
    ];

    public static IslandActivity? Find(string id) =>
        Activities.FirstOrDefault(activity => string.Equals(activity.Id, id, StringComparison.Ordinal));
}
