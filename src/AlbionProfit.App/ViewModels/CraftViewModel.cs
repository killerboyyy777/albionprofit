using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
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
    private double _hideoutQualityBonus;
    private double _feePer100Nutrition = 8;
    private int _specLevel;
    private CraftResult? _result;
    private string _cheapestCity = "";
    private string _basisLabel = "Snapshot estimate only - no actual trades recorded.";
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
        // The Black Market is a sell destination, never a place to buy inputs or craft.
        foreach (var city in CraftingCalculator.CraftCities(AodpOptions.DefaultLocations)) Cities.Add(city);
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

    private string CalculatorName => IsRefining ? "Refining" : "Crafting";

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

    /// <summary>Specialized hideout bonus from quality buildings (separate from general PL).</summary>
    public double HideoutQualityBonus
    {
        get => _hideoutQualityBonus;
        set => SetProperty(ref _hideoutQualityBonus, value);
    }

    public double FeePer100Nutrition
    {
        get => _feePer100Nutrition;
        set => SetProperty(ref _feePer100Nutrition, value);
    }

    /// <summary>Effective spec: the consolidated spec value or mastery plus sibling nodes.</summary>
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
            var profile = AppServices.ActiveCharacter;
            var server = AppServices.Account.Server;
            var cities = profile is null ? CityPair.Default(City) : TradePreferences.Cities(profile, CalculatorName);
            var channels = profile is null
                ? AppServices.Account.Channels
                : TradePreferences.Channels(profile, AppServices.Account, CalculatorName);
            var craftCity = string.IsNullOrWhiteSpace(cities.Buy) ? City : cities.Buy;
            City = craftCity;

            var materials = AppServices.CraftCatalog.ResolveTree(ItemId).Select(line => line.Id).Distinct().ToArray();
            var prices = await PricedAsync(materials, craftCity, channels.Buy, true).ConfigureAwait(true);
            var sellPrice = (await PricedAsync([ItemId], cities.Sell, channels.Sell, false)
                .ConfigureAwait(true)).GetValueOrDefault(ItemId);
            // The Black Market has no posted orders: its exit is always a standing
            // bid, never the configured posted-sell ask (which is normally 0 there).
            var bmPrice = (await PricedAsync([ItemId], CraftingCalculator.BlackMarketCity,
                MarketChannel.Instant, false).ConfigureAwait(true)).GetValueOrDefault(ItemId);
            var item = AppServices.Catalog.Items.GetValueOrDefault(ItemId);
            var category = ProfileCategories.For(item?.Category, ItemId);
            var spec = SpecLevel > 0 ? SpecLevel : profile?.SpecLevels.GetValueOrDefault(category, 0) ?? 0;
            var taxRate = TaxResolver.RateFor(AppServices.Premium, AppServices.Account.DefaultTaxRate);

            var input = new CraftInput
            {
                ItemId = ItemId,
                City = craftCity,
                Specialty = Specialty,
                Focus = Focus,
                DailyBonus = DailyBonus,
                HideoutBonus = HideoutBonus,
                HideoutQualityBonus = HideoutQualityBonus,
                FeePer100Nutrition = FeePer100Nutrition,
                SpecLevel = spec,
                Premium = AppServices.Premium,
                TaxRate = taxRate,
                Channels = channels,
                Refining = IsRefining,
                MaterialPrices = prices,
                BmBuyPrice = bmPrice,
                CitySellPrice = sellPrice,
                JournalCity = craftCity
            };

            Result = IsRefining
                ? RefiningCalculator.Calculate(input, AppServices.CraftCatalog)
                : CraftingCalculator.Calculate(input, AppServices.CraftCatalog);

            CheapestCity = await FindCheapestCityAsync(materials, spec, channels).ConfigureAwait(true);
            var actual = await ActualBasisAsync(profile).ConfigureAwait(true);
            // The old label summed material UNIT prices and called that "estimated buy".
            // Show the calculator's per-unit cost next to the explicit basis label.
            BasisLabel = BasisText(actual, Result.CostPerUnit, sellPrice);
            if (Result.MissingMaterial is not null)
                SetStatusError($"No price for {Result.MissingMaterial}; cost is incomplete.");
            else
                Status = Result.FeeKnown ? "Cost uses exact station fee." : "Item value missing: station fee excluded.";

            // With a price missing there is no profit to screen; keep the missing-price
            // diagnostic above rather than replacing it with a doability verdict.
            if (Result.MissingMaterial is null)
            {
                var basis = ActualProfitBasis.Craft(actual, Result.CostPerUnit);
                var candidate = new Opportunity(IsRefining ? "Refining" : "Crafting", "craft", ItemId, "Black Market",
                    Result.MarginBm, 0, Result.MarginBm / Math.Max(AppServices.TimePerFlip.TotalHours, 0.01),
                    1, 2, DateTimeOffset.UtcNow, 1, (long)Math.Max(0, Result.TotalSilverCost),
                    ActualProfit: basis?.Profit, ProfitBasis: basis?.Basis);
                var verdict = AppServices.Doability.Evaluate(candidate, profile ?? new CharacterProfile(), profile?.Filters);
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

    /// <summary>Reads both sides of the book and lets the per-calculator channel pick the leg.</summary>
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

    private async Task<string> FindCheapestCityAsync(string[] materials, int spec, MarketChannelPair channels)
    {
        if (materials.Length == 0) return "";
        var cities = CraftingCalculator.CraftCities(Cities);
        var server = AppServices.Account.Server;
        // One query returns every city; bids are only needed when a buy is posted.
        var asks = await SnapshotPrices.LoadByCityAsync(AppServices.Market, server, materials, cities)
            .ConfigureAwait(true);
        var bids = new Dictionary<string, IReadOnlyDictionary<string, long>>(StringComparer.Ordinal);
        if (channels.Buy == MarketChannel.Order)
            foreach (var city in cities)
                bids[city] = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, materials, city)
                    .ConfigureAwait(true);

        var best = double.MaxValue;
        var bestCity = "";
        foreach (var city in cities)
        {
            var prices = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var id in materials)
                prices[id] = ChannelPricing.PriceFor(channels.Buy, true,
                    asks.GetValueOrDefault(MarketQuote.KeyFor(id, city, 1)),
                    bids.GetValueOrDefault(city)?.GetValueOrDefault(id) ?? 0);
            var input = new CraftInput
            {
                ItemId = ItemId, City = city, Specialty = Specialty, Focus = Focus, DailyBonus = DailyBonus,
                HideoutBonus = HideoutBonus, HideoutQualityBonus = HideoutQualityBonus,
                FeePer100Nutrition = FeePer100Nutrition, Channels = channels,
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
