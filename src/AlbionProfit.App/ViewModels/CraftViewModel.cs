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

public sealed class CraftViewModel : INotifyPropertyChanged
{
    private string _itemId = "";
    private string _city = "Bridgewatch";
    private bool _specialty = true;
    private bool _focus;
    private double _dailyBonus;
    private double? _hideoutBonus;
    private double _feePer100Nutrition = 8;
    private int _specLevel;
    private CraftResult? _result;
    private string _cheapestCity = "";
    private string _status = "Pick an item and calculate.";
    private bool _statusIsError;

    public CraftViewModel(bool refining)
    {
        RefreshDailyBonus();
        // Keep the displayed bonus in step with a switch as well as with the clock;
        // the authoritative recomputation happens on every calculation below.
        AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(RefreshDailyBonus);
        IsRefining = refining;
        Title = refining ? "Refining" : "Crafting";
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
        foreach (var id in AppServices.CraftCatalog.Recipes.Keys.OrderBy(id => id, StringComparer.Ordinal)) Items.Add(id);
        ItemId = Items.FirstOrDefault() ?? "";
        CalculateCommand = new RelayCommand(CalculateAsync);
        MarkTakenCommand = new RelayCommand(
            async () =>
            {
                var result = Result;
                if (result is null || result.MissingMaterial is not null) return;
                await AppServices.MarkTakenAsync(IsRefining ? "refine" : "craft", ItemId, result.MarginBm)
                    .ConfigureAwait(true);
                Status = $"Marked {ItemId} taken.";
            },
            _ => Result is { MissingMaterial: null });
        MarkPlacedCommand = new RelayCommand(
            async () =>
            {
                var result = Result;
                if (result is null || result.MissingMaterial is not null) return;
                await AppServices.MarkPlacedAsync(IsRefining ? "refine" : "craft", ItemId, result.MarginBm)
                    .ConfigureAwait(true);
                Status = $"Marked {ItemId} placed.";
            },
            _ => Result is { MissingMaterial: null });
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsRefining { get; }

    public string Title { get; }

    public ObservableCollection<string> Items { get; } = [];

    public ObservableCollection<string> Cities { get; } = [];

    public ICommand CalculateCommand { get; }

    public ICommand MarkTakenCommand { get; }

    public ICommand MarkPlacedCommand { get; }

    public string ItemId
    {
        get => _itemId;
        set => SetProperty(ref _itemId, value);
    }

    public string City
    {
        get => _city;
        set => SetProperty(ref _city, value);
    }

    public bool Specialty
    {
        get => _specialty;
        set => SetProperty(ref _specialty, value);
    }

    public bool Focus
    {
        get => _focus;
        set => SetProperty(ref _focus, value);
    }

    public double DailyBonus
    {
        get => _dailyBonus;
        set => SetProperty(ref _dailyBonus, value);
    }

    public double? HideoutBonus
    {
        get => _hideoutBonus;
        set => SetProperty(ref _hideoutBonus, value);
    }

    public double FeePer100Nutrition
    {
        get => _feePer100Nutrition;
        set => SetProperty(ref _feePer100Nutrition, value);
    }

    public int SpecLevel
    {
        get => _specLevel;
        set => SetProperty(ref _specLevel, value);
    }

    public CraftResult? Result
    {
        get => _result;
        set
        {
            if (!SetProperty(ref _result, value)) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasMissingPrice)));
            (MarkTakenCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkPlacedCommand as RelayCommand)?.RaiseCanExecuteChanged();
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
        : $"Cheapest craft city: {CheapestCity}";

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

    /// <summary>The daily bonus rolls over at 10:00 UTC; never keep a stale value.</summary>
    private void RefreshDailyBonus() =>
        DailyBonus = AlbionProfit.App.Calc.DailyBonus.Auto(DateTimeOffset.UtcNow);

    private async Task CalculateAsync()
    {
        if (string.IsNullOrWhiteSpace(ItemId)) return;
        // Recompute on every pass: a session started before 10:00 UTC must not carry
        // the pre-reset bonus for the rest of the day.
        RefreshDailyBonus();
        Status = "Calculating…";
        try
        {
            var materials = AppServices.CraftCatalog.ResolveTree(ItemId).Select(line => line.Id).Distinct().ToArray();
            var prices = await PricesAsync(materials, City).ConfigureAwait(true);
            var exits = await PricesAsync([ItemId], null).ConfigureAwait(true);
            var bmPrice = await BmPriceAsync(ItemId).ConfigureAwait(true);
            var profile = AppServices.ActiveCharacter;
            var item = AppServices.Catalog.Items.GetValueOrDefault(ItemId);
            var category = ProfileCategories.For(item?.Category, ItemId);
            var spec = SpecLevel > 0 ? SpecLevel : profile?.SpecLevels.GetValueOrDefault(category, 0) ?? 0;

            var input = new CraftInput
            {
                ItemId = ItemId,
                City = City,
                Specialty = Specialty,
                Focus = Focus,
                DailyBonus = DailyBonus,
                HideoutBonus = HideoutBonus,
                FeePer100Nutrition = FeePer100Nutrition,
                SpecLevel = spec,
                Premium = AppServices.Premium,
                TaxRate = AppServices.Premium ? Math.Min(AppServices.Account.DefaultTaxRate, 0.04)
                    : AppServices.Account.DefaultTaxRate,
                Refining = IsRefining,
                MaterialPrices = prices,
                BmBuyPrice = bmPrice,
                CitySellPrice = exits.GetValueOrDefault(ItemId),
                JournalCity = City
            };

            Result = IsRefining
                ? RefiningCalculator.Calculate(input, AppServices.CraftCatalog)
                : CraftingCalculator.Calculate(input, AppServices.CraftCatalog);

            CheapestCity = await FindCheapestCityAsync(materials, spec).ConfigureAwait(true);
            if (Result.MissingMaterial is not null)
                SetStatusError($"No price for {Result.MissingMaterial}; cost is incomplete.");
            else
                Status = Result.FeeKnown ? "Cost uses exact station fee." : "Item value missing: station fee excluded.";

            // With a price missing there is no profit to screen; keep the missing-price
            // diagnostic above rather than replacing it with a doability verdict.
            if (Result.MissingMaterial is null)
            {
                var candidate = new Opportunity(IsRefining ? "Refining" : "Crafting", "craft", ItemId, "Black Market",
                    Result.MarginBm, 0, Result.MarginBm / Math.Max(AppServices.TimePerFlip.TotalHours, 0.01),
                    1, 2, DateTimeOffset.UtcNow, 1, (long)Math.Max(0, Result.TotalSilverCost));
                var verdict = AppServices.Doability.Evaluate(candidate, AppServices.ActiveCharacter ?? new CharacterProfile(), AppServices.ActiveCharacter?.Filters);
                if (!verdict.Allowed)
                {
                    Result = null;
                    SetStatusError("Can't do: " + string.Join(", ", verdict.Reasons));
                }
            }
        }
        catch (Exception exception)
        {
            SetStatusError(exception.Message);
        }
    }

    private async Task<IReadOnlyDictionary<string, long>> PricesAsync(string[] ids, string? city)
    {
        if (ids.Length == 0) return new Dictionary<string, long>(StringComparer.Ordinal);
        var quotes = await AppServices.Market.GetQuotesAsync(
            AppServices.Account.Server, ids, AodpOptions.DefaultLocations, [1]).ConfigureAwait(true);
        return quotes.Where(quote => quote.SellPriceMin > 0)
            .GroupBy(quote => quote.ItemId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => city is null
                    ? group.Min(quote => quote.SellPriceMin)
                    : group.FirstOrDefault(quote => string.Equals(quote.Location, city, StringComparison.Ordinal))?.SellPriceMin
                      ?? group.Min(quote => quote.SellPriceMin),
                StringComparer.Ordinal);
    }

    private async Task<long> BmPriceAsync(string itemId)
    {
        var quotes = await AppServices.Market.GetQuotesAsync(
            AppServices.Account.Server, [itemId], ["Black Market"], [1]).ConfigureAwait(true);
        return quotes.Where(quote => quote.BuyPriceMax > 0).Select(quote => quote.BuyPriceMax).DefaultIfEmpty(0).Max();
    }

    private async Task<string> FindCheapestCityAsync(string[] materials, int spec)
    {
        if (materials.Length == 0) return "";
        // One query returns every city; the old loop refetched the same quotes eight times.
        var quotes = await AppServices.Market.GetQuotesAsync(
            AppServices.Account.Server, materials, AodpOptions.DefaultLocations, [1]).ConfigureAwait(true);
        var best = double.MaxValue;
        var bestCity = "";
        foreach (var city in Cities)
        {
            var prices = quotes.Where(quote => quote.SellPriceMin > 0
                                               && string.Equals(quote.Location, city, StringComparison.Ordinal))
                .GroupBy(quote => quote.ItemId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Min(quote => quote.SellPriceMin),
                    StringComparer.Ordinal);
            var input = new CraftInput
            {
                ItemId = ItemId, City = city, Specialty = Specialty, Focus = Focus, DailyBonus = DailyBonus,
                HideoutBonus = HideoutBonus, FeePer100Nutrition = FeePer100Nutrition,
                SpecLevel = spec, Premium = AppServices.Premium, Refining = IsRefining,
                MaterialPrices = prices, JournalCity = city
            };
            var candidate = CraftingCalculator.Calculate(input, AppServices.CraftCatalog);
            if (candidate.MissingMaterial is not null) continue; // incomplete costs must not win
            var cost = candidate.TotalSilverCost;
            if (cost < best)
            {
                best = cost;
                bestCity = city;
            }
        }
        return bestCity;
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
