using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

/// <summary>User-facing label paired with the exit gesture it selects.</summary>
public sealed record ExitGestureOption(string Display, ExitGesture Value);

public sealed class FlipperViewModel : INotifyPropertyChanged
{
    private string _buyCity = "Bridgewatch";
    private string _sellCity = "Black Market";
    private ExitGesture _gesture = ExitGesture.FillBuyOrder;
    private FlipResult? _selectedRow;
    private string _status = "Scan the SQLite snapshot to find flips.";
    private bool _statusIsError;
    private string _stabilityText = "";

    public FlipperViewModel()
    {
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
        ExitStrategies =
        [
            new ExitGestureOption("Fill buy order", ExitGesture.FillBuyOrder),
            new ExitGestureOption("Post sell order", ExitGesture.PostSellOrder)
        ];
        ScanCommand = new RelayCommand(ScanAsync);
        AddToWatchlistCommand = new RelayCommand(AddToWatchlistAsync, _ => SelectedRow is not null);
        MarkTakenCommand = new RelayCommand(MarkTakenAsync, _ => SelectedRow is not null);
        MarkPlacedCommand = new RelayCommand(
            () =>
            {
                var row = SelectedRow;
                if (row is null) return;
                _ = AppServices.MarkPlacedAsync("trade", row.ItemId, row.NetProfit);
            },
            _ => SelectedRow is not null);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<ExitGestureOption> ExitStrategies { get; }

    public ObservableCollection<string> Cities { get; } = [];

    public ResettableCollection<FlipResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand ScanCommand { get; }

    public ICommand AddToWatchlistCommand { get; }

    public ICommand MarkTakenCommand { get; }

    public ICommand MarkPlacedCommand { get; }

    public string BuyCity
    {
        get => _buyCity;
        set => SetProperty(ref _buyCity, value);
    }

    public string SellCity
    {
        get => _sellCity;
        set => SetProperty(ref _sellCity, value);
    }

    public ExitGesture Gesture
    {
        get => _gesture;
        set => SetProperty(ref _gesture, value);
    }

    public FlipResult? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value)) return;
            (AddToWatchlistCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkTakenCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkPlacedCommand as RelayCommand)?.RaiseCanExecuteChanged();
            // The stability line belongs to the row the user is inspecting, not to row 0.
            if (value is not null) _ = LoadStabilityAsync(value);
            else StabilityText = "";
        }
    }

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

    public string StabilityText
    {
        get => _stabilityText;
        set => SetProperty(ref _stabilityText, value);
    }

    private async Task LoadStabilityAsync(FlipResult row)
    {
        try
        {
            var query = new AlbionProfit.App.Data.AodpQuery
            {
                Locations = [row.BuyCity, row.SellCity],
                Qualities = [row.Quality],
                TimeScale = "24",
                Count = 21
            };
            var blocks = await AppServices.Aodp.GetHistoryDataAsync([row.ItemId], query).ConfigureAwait(true);
            // A slower response for a row the user has since left must not overwrite the
            // stability line that belongs to the row currently being inspected.
            if (!ReferenceEquals(SelectedRow, row)) return;
            // One PriceDay needs both city averages for the same date, otherwise the replay
            // sees a zero spread and reports 0% no matter how stable the route was.
            var days = blocks
                .Where(block => string.Equals(block.Location, row.BuyCity, StringComparison.Ordinal)
                                || string.Equals(block.Location, row.SellCity, StringComparison.Ordinal))
                .SelectMany(block => (block.Data ?? []).Select(point => new
                {
                    Date = DateTimeOffset.Parse(point.Timestamp, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).UtcDateTime.Date,
                    block.Location,
                    point.AvgPrice
                }))
                .GroupBy(point => point.Date)
                .Select(group =>
                {
                    var buy = group.FirstOrDefault(point => string.Equals(point.Location, row.BuyCity, StringComparison.Ordinal))?.AvgPrice ?? 0;
                    var sell = group.FirstOrDefault(point => string.Equals(point.Location, row.SellCity, StringComparison.Ordinal))?.AvgPrice ?? 0;
                    return new PriceDay(new DateTimeOffset(group.Key, TimeSpan.Zero), buy, sell);
                })
                .Where(day => day.Buy > 0 && day.Sell > 0)
                .OrderBy(day => day.Date)
                .ToArray();
            // Fees are ADDITIVE on each posted leg's own gross (FlipCalculator.Fees),
            // never multiplicative on after-tax proceeds. The buy-leg setup fee is a
            // cost on the purchase, not a charge on the sale: keep the two rates apart
            // so the replay cannot apply the buy fee to the sell value.
            var account = AppServices.Account;
            var taxRate = TaxResolver.RateFor(AppServices.Premium, account.DefaultTaxRate);
            var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
            var channels = TradePreferences.Channels(profile, account, "Flipper");
            var sellChannel = row.Gesture == ExitGesture.PostSellOrder
                ? MarketChannel.Order : MarketChannel.Instant;
            var buySetupRate = ChannelPricing.SetupFeeRate(channels.Buy);
            var sellSetupRate = ChannelPricing.SetupFeeRate(sellChannel);
            var result = StabilityReplay.Replay(row.BuyPrice, row.SellPrice, taxRate, days,
                buySetupRate: buySetupRate, sellSetupRate: sellSetupRate);
            StabilityText = result.Days == 0 ? "Not enough history for a stability check"
                : $"Profitable on {result.ProfitableDays}/{result.Days} recent days ({result.HitRate:P0})";
        }
        catch (Exception exception)
        {
            if (!ReferenceEquals(SelectedRow, row)) return;
            StabilityText = $"Stability check unavailable: {exception.Message}";
        }
    }

    public async Task ScanAsync()
    {
        var ids = AppServices.CurrentHotSet.Take(150).ToArray();
        if (ids.Length == 0)
        {
            SetStatusError("No hot-set items yet. Save a profile or add a watchlist item first.");
            return;
        }

        var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
        var account = AppServices.Account;
        // Per-character/per-calculator choices win; the toolbar selections are the fallback.
        var channels = TradePreferences.Channels(profile, account, "Flipper");
        var cities = TradePreferences.Cities(profile, "Flipper");
        if (!profile.CalculatorCities.ContainsKey("Flipper"))
            cities = new CityPair(BuyCity, SellCity);
        var gesture = channels.Sell == MarketChannel.Order
            ? ExitGesture.PostSellOrder : ExitGesture.FillBuyOrder;

        Status = "Scanning snapshot…";
        StabilityText = "";
        try
        {
            var results = await AppServices.Flipper.ScanAsync(
                account.Server, ids, [cities.Buy], [cities.Sell],
                account, profile, gesture, AppServices.TimePerFlip,
                AppServices.FlipFilters, cancellationToken: default, channels: channels).ConfigureAwait(true);

            var hidden = 0;
            var allowed = new List<FlipResult>();
            var character = AppServices.Sessions?.CurrentCharacter ?? "";
            foreach (var row in results.Where(row => row.IsAllowed))
            {
                var (actual, basis) = await OpportunityCollector.LookupActualAsync(character, row.ItemId)
                    .ConfigureAwait(true);
                var candidate = new Opportunity("Flipper", "flip", row.ItemId, row.Route,
                    row.NetProfit, row.RoiPercent, row.SilverPerHour, 1, 2, DateTimeOffset.UtcNow, 1,
                    row.BuyPrice, ActualProfit: actual, ProfitBasis: basis);
                if (!AppServices.Doability.Evaluate(candidate, profile, profile.Filters).Allowed)
                {
                    hidden++;
                    continue;
                }
                allowed.Add(row);
            }
            Rows.ResetWith(allowed);
            RowsView.Refresh();
            var freshness = PriceStatus(allowed);
            Status = $"{Rows.Count} allowed flips · {results.Count - Rows.Count} filtered out"
                     + (hidden > 0 ? $" · {hidden} hidden by doability" : "")
                     + freshness;
        }
        catch (Exception exception)
        {
            SetStatusError(exception.Message);
        }
    }

    private async Task MarkTakenAsync()
    {
        var row = SelectedRow;
        if (row is null) return;
        try
        {
            await AppServices.MarkTakenAsync("trade", row.ItemId, row.NetProfit).ConfigureAwait(true);
            Status = $"{row.ItemId} marked taken.";
        }
        catch (Exception exception)
        {
            SetStatusError(exception.Message);
        }
    }

    private async Task AddToWatchlistAsync()
    {
        if (SelectedRow is null) return;
        await AppServices.AddToWatchlistAsync(SelectedRow.ItemId, SelectedRow.BuyCity, SelectedRow.Quality)
            .ConfigureAwait(true);
        Status = $"{SelectedRow.ItemId} added to watchlist and hot set.";
    }

    /// <summary>Carries the price source and the oldest snapshot age into the status line.</summary>
    private static string PriceStatus(IReadOnlyList<FlipResult> rows)
    {
        if (rows.Count == 0) return "";
        var live = rows.Count(row => string.Equals(row.PriceSource, "live", StringComparison.Ordinal));
        var ages = rows.Where(row => row.PriceAge.HasValue)
            .Select(row => row.PriceAge!.Value).ToArray();
        if (ages.Length == 0) return live > 0 ? " · live prices" : "";
        var source = live == rows.Count ? "live" : live > 0 ? $"{live} live / snapshot" : "snapshot";
        return $" · prices {source}, oldest {ages.Max().TotalMinutes:0} min";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
