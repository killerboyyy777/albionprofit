using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class BlackMarketViewModel : INotifyPropertyChanged
{
    private readonly SelectionDebouncer _selection;
    private FlipResult? _selectedRow;
    private string _status = "Caerleon buy orders to Black Market buy orders.";
    private bool _statusIsError;

    public BlackMarketViewModel()
    {
        ScanCommand = new RelayCommand(ScanAsync);
        AddToWatchlistCommand = new RelayCommand(AddToWatchlistAsync, _ => SelectedRow is not null);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        _selection = new SelectionDebouncer(async (itemId, cancellationToken) =>
        {
            await AppServices.Snapshots.GetQuotesAsync([itemId], cancellationToken: cancellationToken)
                .ConfigureAwait(true);
            await AppServices.Snapshots.RefreshHotSetAsync([itemId], cancellationToken).ConfigureAwait(true);
        });
    }

    /// <summary>Inspecting a row fetches a fresh quote and folds the item into the hot set.</summary>
    public void NotifySelectionChanged() => _selection.Select(SelectedRow?.ItemId);

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<FlipResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand ScanCommand { get; }

    public ICommand AddToWatchlistCommand { get; }

    public FlipResult? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (SetProperty(ref _selectedRow, value))
                (AddToWatchlistCommand as RelayCommand)?.RaiseCanExecuteChanged();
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

    public async Task ScanAsync()
    {
        var ids = AppServices.CurrentHotSet.Take(150).ToArray();
        if (ids.Length == 0)
        {
            SetStatusError("No hot-set items yet. Save a profile or add a watchlist item first.");
            return;
        }

        var account = AppServices.Account;
        var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
        var channels = TradePreferences.Channels(profile, account, "Black Market");
        var cities = TradePreferences.Cities(profile, "Black Market");
        if (!profile.CalculatorCities.ContainsKey("Black Market"))
            cities = new CityPair("Caerleon", "Black Market");

        Status = "Scanning snapshot and orderbooks…";
        try
        {
            var results = await AppServices.BlackMarket.ScanAsync(
                account.Server, ids, account, profile,
                AppServices.TimePerFlip, TimeSpan.FromMinutes(10),
                AppServices.FlipFilters, default, channels, cities).ConfigureAwait(true);

            Rows.Clear();
            foreach (var row in results.Where(row => row.IsAllowed)) Rows.Add(row);
            RowsView.Refresh();
            var ages = Rows.Where(row => row.PriceAge.HasValue)
                .Select(row => row.PriceAge!.Value).ToArray();
            var age = ages.Length == 0 ? "" : $" · oldest price {ages.Max().TotalMinutes:0} min";
            Status = $"{Rows.Count} instant flips · orderbook used where the snapshot was old{age}";
        }
        catch (Exception exception)
        {
            SetStatusError(exception.Message);
        }
    }

    private async Task AddToWatchlistAsync()
    {
        if (SelectedRow is null) return;
        await AppServices.AddToWatchlistAsync(SelectedRow.ItemId, SelectedRow.BuyCity ?? "Caerleon", SelectedRow.Quality)
            .ConfigureAwait(true);
        Status = $"{SelectedRow.ItemId} added to watchlist and hot set.";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
