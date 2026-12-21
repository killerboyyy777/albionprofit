using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class SniperViewModel : INotifyPropertyChanged
{
    private string _status = "Live orders appear here when the capture is running.";
    private bool _statusIsError;

    public SniperViewModel()
    {
        ScanCommand = new RelayCommand(ScanAsync);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<SnipeRow> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand ScanCommand { get; }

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

    public async Task ScanAsync()
    {
        var ids = AppServices.CurrentHotSet.Take(150).ToArray();
        if (ids.Length == 0)
        {
            SetStatusError("No hot-set items yet.");
            return;
        }

        var qualities = new[] { 1, 2, 3, 4, 5 };
        var city = "Black Market";
        var quotes = await AppServices.Market.GetQuotesAsync(
            AppServices.Account.Server, ids, AodpOptions.DefaultLocations, qualities).ConfigureAwait(true);
        var bmByKey = quotes
            .Where(quote => string.Equals(quote.Location, city, StringComparison.Ordinal))
            .GroupBy(quote => quote.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var history = await HistoryStats.LoadAsync(
            AppServices.Aodp, ids, AodpOptions.DefaultLocations, qualities).ConfigureAwait(true);

        var now = DateTimeOffset.UtcNow;
        var maxAge = AppServices.FlipFilters.MaxPriceAge;
        var computed = new List<SnipeRow>();
        foreach (var quote in quotes.Where(quote => quote.Source == QuoteSource.Live && quote.SellPriceMin > 0))
        {
            bmByKey.TryGetValue(MarketQuote.KeyFor(quote.ItemId, city, quote.Quality), out var bm);
            history.TryGetValue(MarketQuote.KeyFor(quote.ItemId, quote.Location, quote.Quality), out var stats);
            // The historical median is the buy-side baseline; the Black Market price
            // is the exit target, so it must not dilute the gap percentage.
            var baseline = stats?.Median ?? 0;
            var order = new LiveOrder(quote.ItemId, quote.Location, quote.Quality, quote.SellPriceMin, 1,
                stats?.Volume ?? 0, quote.ObservedUtc, quote.CharacterName);

            computed.Add(SniperCalculator.Evaluate(
                order,
                baseline,
                FreshBlackMarketBid(bm, now, maxAge),
                AppServices.Premium,
                ExitGesture.FillBuyOrder,
                AppServices.FlipFilters.MinVolume7d,
                maxAge.TotalHours,
                accountRate: AppServices.Account.DefaultTaxRate));
        }

        Rows.Clear();
        foreach (var row in computed.OrderByDescending(row => row.Margin)) Rows.Add(row);
        RowsView.Refresh();
        Status = $"{Rows.Count(r => r.IsDeal)} deals · {Rows.Count} live orders";
    }

    /// <summary>
    /// The sniper checks the entry order's age; the Black Market exit needs the same
    /// treatment. A bid older than the filter window must not keep a deal alive.
    /// An undated bid is missing (stale) because its age cannot be verified - the same
    /// one rule as FreshPrice.IsStale and SnapshotPrices.IsFresh - so it never falls
    /// back to the observation timestamp to count as fresh.
    /// </summary>
    internal static long FreshBlackMarketBid(MarketQuote? bm, DateTimeOffset now, TimeSpan maxAge)
    {
        if (bm is null || bm.BuyPriceMax <= 0 || bm.BuyPriceMaxAt is null) return 0;
        return now - bm.BuyPriceMaxAt.Value <= maxAge ? bm.BuyPriceMax : 0;
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

