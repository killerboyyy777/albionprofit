using System.Collections.ObjectModel;
using System.ComponentModel;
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
    private string _itemId = "";
    private string _city = "Bridgewatch";
    private bool _focus;
    private bool _specialty = true;
    private double _dailyBonus;
    private double _fee = 8;
    private int _specLevel;
    private CookingResult? _result;
    private string _cheapestCity = "";
    private string _status = "Pick a meal or potion and calculate.";
    private bool _statusIsError;

    public CookingViewModel()
    {
        // Auto is the default; the view's Daily % box remains a manual override.
        DailyBonus = AlbionProfit.App.Calc.DailyBonus.Auto(DateTimeOffset.UtcNow);
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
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
        var item = AppServices.Catalog.Items.GetValueOrDefault(ItemId);
        var category = ProfileCategories.For(item?.Category, ItemId);
        var spec = SpecLevel > 0 ? SpecLevel : AppServices.ActiveCharacter?.SpecLevels.GetValueOrDefault(category, 0) ?? 0;
        var materials = AppServices.CraftCatalog.ResolveTree(ItemId).Select(line => line.Id).Distinct().ToArray();
        var prices = await SnapshotPrices.LoadAsync(AppServices.Market, AppServices.Account.Server, materials, City).ConfigureAwait(true);
        var sell = await SnapshotPrices.LoadAsync(AppServices.Market, AppServices.Account.Server, [ItemId]).ConfigureAwait(true);
        var bm = await SnapshotPrices.BuyOrderAsync(AppServices.Market, AppServices.Account.Server, ItemId, "Black Market").ConfigureAwait(true);
        var best = double.MaxValue;
        var bestCity = "";
        foreach (var city in Cities)
        {
            var cityPrices = await SnapshotPrices.LoadAsync(AppServices.Market, AppServices.Account.Server, materials, city).ConfigureAwait(true);
            var candidate = CraftingCalculator.Calculate(Input(ItemId, cityPrices, spec, city), AppServices.CraftCatalog);
            if (candidate.MissingMaterial is not null) continue; // incomplete costs must not win
            var cost = candidate.CostPerUnit;
            if (cost < best) { best = cost; bestCity = city; }
        }

        Result = CookingCalculator.Calculate(Input(ItemId, prices, spec, City) with
        {
            CitySellPrice = sell.GetValueOrDefault(ItemId),
            BmBuyPrice = bm
        }, AppServices.CraftCatalog);
        CheapestCity = bestCity;
        if (Result.MissingMaterial is not null)
            SetStatusError($"No price for {Result.MissingMaterial}.");
        else
            Status = $"Batch of {Result.Batch}.";
    }

    private CraftInput Input(string id, IReadOnlyDictionary<string, long> prices, int spec, string city) => new()
    {
        ItemId = id,
        City = city,
        Specialty = Specialty,
        Focus = Focus,
        DailyBonus = DailyBonus,
        FeePer100Nutrition = Fee,
        SpecLevel = spec,
        Premium = AppServices.Premium,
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
