using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class CookingViewModel : INotifyPropertyChanged
{
    private const string CalculatorName = "Cooking";

    private string _itemId = "";
    private string _city = "Bridgewatch";
    private bool _focus;
    private bool _specialty = true;
    private double _dailyBonus;
    private double _fee = 8;
    private int _specLevel;
    private CookingResult? _result;
    private string _cheapestCity = "";
    private string _basisLabel = "Snapshot estimate only - no actual trades recorded.";
    private string _status = "Pick a meal or potion and calculate.";
    private bool _statusIsError;

    public CookingViewModel()
    {
        // Auto is the default; the view's Daily % box remains a manual override.
        DailyBonus = AlbionProfit.App.Calc.DailyBonus.Auto(DateTimeOffset.UtcNow);
        foreach (var city in CraftingCalculator.CraftCities(AodpOptions.DefaultLocations)) Cities.Add(city);
        foreach (var id in AppServices.CraftCatalog.Batches.Keys.OrderBy(id => id, StringComparer.Ordinal))
            Items.Add(id);
        ItemId = Items.FirstOrDefault() ?? "";
        CalculateCommand = new RelayCommand(CalculateAsync);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Items { get; } = [];

    public ObservableCollection<string> Cities { get; } = [];

    public ICommand CalculateCommand { get; }

    public string ItemId { get => _itemId; set => SetProperty(ref _itemId, value); }

    public string City { get => _city; set => SetProperty(ref _city, value); }

    public bool Focus { get => _focus; set => SetProperty(ref _focus, value); }

    public bool Specialty { get => _specialty; set => SetProperty(ref _specialty, value); }

    public double DailyBonus { get => _dailyBonus; set => SetProperty(ref _dailyBonus, value); }

    public double Fee { get => _fee; set => SetProperty(ref _fee, value); }

    /// <summary>Effective spec: consolidated spec value or mastery plus sibling nodes.</summary>
    public int SpecLevel { get => _specLevel; set => SetProperty(ref _specLevel, value); }

    public CookingResult? Result
    {
        get => _result;
        set
        {
            if (!SetProperty(ref _result, value)) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasMissingPrice)));
        }
    }

    /// <summary>True when a material price is absent, so the view hides derived costs and margins.</summary>
    public bool HasMissingPrice => Result?.MissingMaterial is not null;

    /// <summary>Snapshot estimate beside any captured actual buy/sell basis for this item.</summary>
    public string BasisLabel
    {
        get => _basisLabel;
        private set => SetProperty(ref _basisLabel, value);
    }

    public string CheapestCity
    {
        get => _cheapestCity;
        set
        {
            SetProperty(ref _cheapestCity, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheapestCityLabel)));
        }
    }

    /// <summary>Empty when no city has complete prices, so the label can disappear.</summary>
    public string CheapestCityLabel => string.IsNullOrWhiteSpace(CheapestCity)
        ? ""
        : $"Cheapest city: {CheapestCity}";

    public string Status
    {
        get => _status;
        set
        {
            SetProperty(ref _status, value);
            StatusIsError = false;
        }
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public void SetStatusError(string message)
    {
        Status = message;
        StatusIsError = true;
    }

    private async Task CalculateAsync()
    {
        if (string.IsNullOrWhiteSpace(ItemId)) return;
        var profile = AppServices.ActiveCharacter;
        var server = AppServices.Account.Server;
        var cities = profile is null ? CityPair.Default(City) : TradePreferences.Cities(profile, CalculatorName);
        var channels = profile is null
            ? AppServices.Account.Channels
            : TradePreferences.Channels(profile, AppServices.Account, CalculatorName);
        var craftCity = string.IsNullOrWhiteSpace(cities.Buy) ? City : cities.Buy;
        City = craftCity;

        var item = AppServices.Catalog.Items.GetValueOrDefault(ItemId);
        var category = ProfileCategories.For(item?.Category, ItemId);
        var spec = SpecLevel > 0 ? SpecLevel : profile?.SpecLevels.GetValueOrDefault(category, 0) ?? 0;
        var materials = AppServices.CraftCatalog.ResolveTree(ItemId).Select(line => line.Id).Distinct().ToArray();
        var prices = await PricedAsync(materials, craftCity, channels.Buy, true).ConfigureAwait(true);
        var sell = await PricedAsync([ItemId], cities.Sell, channels.Sell, false).ConfigureAwait(true);
        var bm = await PricedAsync([ItemId], CraftingCalculator.BlackMarketCity, channels.Sell, false)
            .ConfigureAwait(true);
        var best = double.MaxValue;
        var bestCity = "";
        foreach (var city in CraftingCalculator.CraftCities(Cities))
        {
            var cityPrices = await PricedAsync(materials, city, channels.Buy, true).ConfigureAwait(true);
            var candidate = CraftingCalculator.Calculate(Input(ItemId, cityPrices, spec, city, channels), AppServices.CraftCatalog);
            if (candidate.MissingMaterial is not null) continue; // incomplete costs must not win
            var cost = candidate.CostPerUnit;
            if (cost < best) { best = cost; bestCity = city; }
        }

        Result = CookingCalculator.Calculate(Input(ItemId, prices, spec, craftCity, channels) with
        {
            CitySellPrice = sell.GetValueOrDefault(ItemId),
            BmBuyPrice = bm.GetValueOrDefault(ItemId)
        }, AppServices.CraftCatalog);
        CheapestCity = bestCity;
        var actual = await ActualBasisAsync(profile).ConfigureAwait(true);
        // Finding 5: a bare sum of material unit prices is not the estimated cost.
        // Show the calculator's per-unit cost, as CraftViewModel does.
        BasisLabel = BasisText(actual, Result.CostPerUnit, sell.GetValueOrDefault(ItemId));
        if (Result.MissingMaterial is not null)
            SetStatusError($"No price for {Result.MissingMaterial}.");
        else
            Status = $"Batch of {Result.Batch}.";
    }

    private async Task<IReadOnlyDictionary<string, long>> PricedAsync(
        IReadOnlyList<string> ids, string city, MarketChannel channel, bool isBuy)
    {
        if (ids.Count == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var server = AppServices.Account.Server;
        var asks = await SnapshotPrices.LoadAsync(AppServices.Market, server, ids, city).ConfigureAwait(true);
        var bids = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, ids, city).ConfigureAwait(true);
        return ids.Distinct(StringComparer.Ordinal).ToDictionary(
            id => id,
            id => ChannelPricing.PriceFor(channel, isBuy,
                asks.GetValueOrDefault(id), bids.GetValueOrDefault(id)),
            StringComparer.Ordinal);
    }

    private async Task<ActualBasis> ActualBasisAsync(CharacterProfile? profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.Name) || AppServices.ActualTrades is null)
            return new ActualBasis(null, null, 0, 0);
        var trades = await AppServices.ActualTrades.ListAsync(profile.Name, ItemId).ConfigureAwait(true);
        return ActualCostBasis.From(trades);
    }

    internal static string BasisText(ActualBasis actual, double estimatedCost, long estimatedSell)
    {
        if (!actual.HasBuy && !actual.HasSell) return "Snapshot estimate only - no actual trades recorded.";
        // The UI is pinned to en-US, so every figure here must use the same invariant
        // grouping (",") as the grids even when the thread culture is de-DE (".").
        string Format(double? price) => price is > 0 ? price.Value.ToString("N0", CultureInfo.InvariantCulture) : "n/a";
        // "Estimated buy" used to be a bare sum of material unit prices; this is the
        // calculator's per-unit cost. The label states which actual figure is shown.
        return string.Format(CultureInfo.InvariantCulture,
            "Estimated cost {0:N0} / sell {1:N0}; actual buy {2} / sell {3} ({4}).",
            estimatedCost, estimatedSell, Format(actual.BuyPrice), Format(actual.SellPrice),
            ActualProfitBasis.CraftLabel);
    }

    private CraftInput Input(string id, IReadOnlyDictionary<string, long> prices, int spec, string city,
        MarketChannelPair channels) => new()
    {
        ItemId = id,
        City = city,
        Specialty = Specialty,
        Focus = Focus,
        DailyBonus = DailyBonus,
        FeePer100Nutrition = Fee,
        SpecLevel = spec,
        Premium = AppServices.Premium,
        // Route through TaxResolver like the other calculators: a missing/invalid
        // account rate falls back to 8% and Premium caps it at 4%.
        TaxRate = TaxResolver.RateFor(AppServices.Premium, AppServices.Account.DefaultTaxRate),
        Channels = channels,
        Refining = false,
        MaterialPrices = prices,
        JournalCity = city
    };

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
