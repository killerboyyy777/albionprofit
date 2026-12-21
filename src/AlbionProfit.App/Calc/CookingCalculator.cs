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
        var nutrition = itemValue * CraftingCalculator.StationFeeRate;

        // The shared engine already applies tax, the posted-order setup fee and the
        // missing-material guard. Reusing its margins keeps cooking and crafting identical.
        var marginsSuppressed = craft.MissingMaterial is not null;
        var marginCity = marginsSuppressed ? 0 : craft.MarginCity;
        var marginBm = marginsSuppressed ? 0 : craft.MarginBm;

        return new CookingResult(
            input.ItemId, batch, nutrition, batch > 0 ? nutrition / batch : nutrition,
            craft.TotalSilverCost, craft.CostPerUnit, craft.FocusCost,
            marginCity, marginBm, craft.MissingMaterial);
    }
}
