using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class FlipperViewModel : INotifyPropertyChanged
{
    private string _buyCity = "Bridgewatch";
    private string _sellCity = "Black Market";
    private ExitGesture _gesture = ExitGesture.FillBuyOrder;
    private FlipResult? _selectedRow;
    private string _status = "Scan the SQLite snapshot to find flips.";

    public FlipperViewModel()
    {
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
        ScanCommand = new RelayCommand(ScanAsync);
        AddToWatchlistCommand = new RelayCommand(AddToWatchlistAsync, _ => SelectedRow is not null);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Array Gestures => Enum.GetValues<ExitGesture>();

    public ObservableCollection<string> Cities { get; } = [];

    public ObservableCollection<FlipResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand ScanCommand { get; }

    public ICommand AddToWatchlistCommand { get; }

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
            if (SetProperty(ref _selectedRow, value))
                (AddToWatchlistCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public async Task ScanAsync()
    {
        var ids = AppServices.CurrentHotSet.Take(150).ToArray();
        if (ids.Length == 0)
        {
            Status = "No hot-set items yet. Save a profile or add a watchlist item first.";
            return;
        }

        var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
        Status = "Scanning snapshot…";
        try
        {
            var results = await AppServices.Flipper.ScanAsync(
                AppServices.Account.Server, ids, [BuyCity], [SellCity],
                AppServices.Account, profile, Gesture, AppServices.TimePerFlip,
                AppServices.FlipFilters, cancellationToken: default).ConfigureAwait(true);

            Rows.Clear();
            foreach (var row in results.Where(row => row.IsAllowed)) Rows.Add(row);
            RowsView.Refresh();
            Status = $"{Rows.Count} allowed flips · {results.Count - Rows.Count} filtered out";
        }
        catch (Exception exception)
        {
            Status = exception.Message;
        }
    }

    private async Task AddToWatchlistAsync()
    {
        if (SelectedRow is null) return;
        await AppServices.AddToWatchlistAsync(SelectedRow.ItemId).ConfigureAwait(true);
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
