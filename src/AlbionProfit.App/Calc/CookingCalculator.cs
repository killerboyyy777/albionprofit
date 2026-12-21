namespace AlbionProfit.App.Calc;

public sealed record CookingResult(
    string ItemId,
    int Batch,
    double Nutrition,
    double NutritionPerUnit,
    double BatchCost,
    double CostPerUnit,
    double FocusCost,
    double MarginCity,
    double MarginBm,
    string? MissingMaterial);

/// <summary>Batch meals and potions: the engine crafts one batch, costs are reported per unit.</summary>
public static class CookingCalculator
{
    public static CookingResult Calculate(CraftInput input, CraftCatalog data)
    {
        var craft = CraftingCalculator.Calculate(input, data);
        var batch = craft.Batch;
        var itemValue = data.ItemValues.GetValueOrDefault(input.ItemId);
        // Station fee per unit is item value × 0.1125 × nutrition/100. The 0.1125
        // value here is already PER UNIT of output; dividing it by the batch again
        // would report a ninth/tenth of the real nutrition cost.
        var nutrition = itemValue * CraftingCalculator.StationFeeRate;

        // The shared engine already applies tax, the posted-order setup fee and the
        // missing-material guard. Reusing its margins keeps cooking and crafting identical.
        var marginsSuppressed = craft.MissingMaterial is not null;
        var marginCity = marginsSuppressed ? 0 : craft.MarginCity;
        var marginBm = marginsSuppressed ? 0 : craft.MarginBm;

        return new CookingResult(
            input.ItemId, batch, nutrition, nutrition,
            craft.TotalSilverCost, craft.CostPerUnit, craft.FocusCost,
            marginCity, marginBm, craft.MissingMaterial);
    }
}
