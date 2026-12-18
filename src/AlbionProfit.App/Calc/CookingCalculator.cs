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
        var nutrition = itemValue * 0.1125;
        var tax = input.Premium ? Math.Min(input.TaxRate, 0.04) : input.TaxRate;
        var marginCity = input.CitySellPrice > 0
            ? input.CitySellPrice * (1d - tax - FlipCalculator.SetupFeeRate) - craft.CostPerUnit : 0;
        var marginBm = input.BmBuyPrice > 0 ? input.BmBuyPrice * (1d - tax) - craft.CostPerUnit : 0;

        return new CookingResult(
            input.ItemId, batch, nutrition, batch > 0 ? nutrition / batch : nutrition,
            craft.TotalSilverCost, craft.CostPerUnit, craft.FocusCost,
            marginCity, marginBm, craft.MissingMaterial);
    }
}
