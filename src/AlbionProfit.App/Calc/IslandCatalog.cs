namespace AlbionProfit.App.Calc;

/// <summary>A farming plot (seed to crop/herb) or pasture (young animal to grown/produce).</summary>
public sealed record IslandActivity(
    string Id,
    string OutputId,
    bool IsPasture,
    int Tier,
    double BaseYield,
    double CyclesPerDay,
    double WaterFocus,
    double YieldBonusPerSpec);

/// <summary>
/// v1 island data: crops, herbs and pastures. Item ids come from ao-bin-dumps;
/// growth constants are game values that may change with patches.
/// </summary>
public static class IslandCatalog
{
    public static readonly IReadOnlyList<IslandActivity> Activities =
    [
        new("T1_FARM_CARROT_SEED", "T1_CARROT", false, 1, 3, 1, 8, 0.01),
        new("T2_FARM_BEAN_SEED", "T2_BEAN", false, 2, 3, 1, 10, 0.01),
        new("T3_FARM_WHEAT_SEED", "T3_WHEAT", false, 3, 3, 1, 12, 0.01),
        new("T4_FARM_TURNIP_SEED", "T4_TURNIP", false, 4, 3, 1, 14, 0.01),
        new("T5_FARM_CABBAGE_SEED", "T5_CABBAGE", false, 5, 3, 1, 16, 0.01),
        new("T6_FARM_POTATO_SEED", "T6_POTATO", false, 6, 3, 1, 18, 0.01),
        new("T7_FARM_CORN_SEED", "T7_CORN", false, 7, 3, 1, 20, 0.01),
        new("T8_FARM_PUMPKIN_SEED", "T8_PUMPKIN", false, 8, 3, 1, 22, 0.01),
        new("T2_FARM_AGARIC_SEED", "T2_AGARIC", false, 2, 3, 1, 10, 0.01),
        new("T3_FARM_COMFREY_SEED", "T3_COMFREY", false, 3, 3, 1, 12, 0.01),
        new("T4_FARM_BURDOCK_SEED", "T4_BURDOCK", false, 4, 3, 1, 14, 0.01),
        new("T5_FARM_TEASEL_SEED", "T5_TEASEL", false, 5, 3, 1, 16, 0.01),
        new("T6_FARM_FOXGLOVE_SEED", "T6_FOXGLOVE", false, 6, 3, 1, 18, 0.01),
        new("T7_FARM_MULLEIN_SEED", "T7_MULLEIN", false, 7, 3, 1, 20, 0.01),
        new("T8_FARM_YARROW_SEED", "T8_YARROW", false, 8, 3, 1, 22, 0.01),
        new("T3_FARM_OX_BABY", "T3_FARM_OX_GROWN", true, 3, 1, 0.25, 20, 0.005),
        new("T4_FARM_OX_BABY", "T4_FARM_OX_GROWN", true, 4, 1, 0.25, 22, 0.005),
        new("T5_FARM_OX_BABY", "T5_FARM_OX_GROWN", true, 5, 1, 0.25, 24, 0.005),
        new("T6_FARM_OX_BABY", "T6_FARM_OX_GROWN", true, 6, 1, 0.25, 26, 0.005),
        new("T7_FARM_OX_BABY", "T7_FARM_OX_GROWN", true, 7, 1, 0.25, 28, 0.005),
        new("T8_FARM_OX_BABY", "T8_FARM_OX_GROWN", true, 8, 1, 0.25, 30, 0.005),
        new("T3_FARM_HORSE_BABY", "T3_FARM_HORSE_GROWN", true, 3, 1, 0.2, 20, 0.005),
        new("T4_FARM_HORSE_BABY", "T4_FARM_HORSE_GROWN", true, 4, 1, 0.2, 22, 0.005),
        new("T5_FARM_HORSE_BABY", "T5_FARM_HORSE_GROWN", true, 5, 1, 0.2, 24, 0.005),
        new("T6_FARM_HORSE_BABY", "T6_FARM_HORSE_GROWN", true, 6, 1, 0.2, 26, 0.005),
        new("T7_FARM_HORSE_BABY", "T7_FARM_HORSE_GROWN", true, 7, 1, 0.2, 28, 0.005),
        new("T8_FARM_HORSE_BABY", "T8_FARM_HORSE_GROWN", true, 8, 1, 0.2, 30, 0.005)
    ];

    public static IslandActivity? Find(string id) =>
        Activities.FirstOrDefault(activity => string.Equals(activity.Id, id, StringComparison.Ordinal));
}
