namespace AlbionProfit.App.Calc;

public sealed record TransportRoute(
    string From,
    string To,
    string ItemId,
    long BuyPrice,
    long SellPrice,
    double WeightPerUnit,
    double CarryWeight,
    double Budget,
    bool Premium,
    bool PostSellOrder,
    TimeSpan TripTime,
    double RiskWeight,
    long TeleportFee = 0);

public sealed record TransportResult(
    string From,
    string To,
    string ItemId,
    int Quantity,
    double GrossProfit,
    double Tax,
    double SetupFee,
    double NetProfit,
    double SilverPerHour,
    double RiskWeight,
    double NetAfterTeleport,
    bool BudgetOk,
    string RejectReason);

/// <summary>One haul: weight and budget cap the quantity, tax and setup fee net the profit.</summary>
public static class TransportCalculator
{
    public static TransportResult Calculate(TransportRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        var taxRate = route.Premium ? 0.04 : 0.08;
        var feeRate = route.PostSellOrder ? FlipCalculator.SetupFeeRate : 0d;
        var reason = "";
        var quantity = 0;

        if (route.BuyPrice <= 0 || route.SellPrice <= 0)
            reason = "Missing price";
        else if (route.WeightPerUnit <= 0)
            reason = "Unknown weight";
        else if (route.BuyPrice >= route.SellPrice * (1d - taxRate - feeRate))
            reason = "No net margin";
        else
        {
            quantity = (int)Math.Floor(Math.Max(0, route.CarryWeight) / route.WeightPerUnit);
            if (route.Budget > 0)
                quantity = Math.Min(quantity, (int)Math.Floor(route.Budget / route.BuyPrice));
        }

        var gross = quantity * (route.SellPrice - (double)route.BuyPrice);
        var tax = quantity * route.SellPrice * taxRate;
        var fee = quantity * route.SellPrice * feeRate;
        var net = gross - tax - fee;
        var hours = Math.Max(route.TripTime.TotalHours, 1d / 3600d);
        var budgetOk = quantity > 0 && (route.Budget <= 0 || quantity * route.BuyPrice <= route.Budget);

        return new TransportResult(route.From, route.To, route.ItemId, quantity, gross, tax, fee, net,
            net / hours, Math.Max(0, route.RiskWeight), net - route.TeleportFee, budgetOk, reason);
    }
}
