using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class TransportViewModel : INotifyPropertyChanged
{
    private string _fromCity = "Bridgewatch";
    private string _itemId = "T4_CLOTH";
    private double _carryWeight = 400;
    private double _budget = 1_000_000;
    private bool _postSellOrder = true;
    private double _tripHours = 1;
    private double _riskWeight = 1;
    private TransportResult? _selectedRow;
    private string _status = "Hauls ranked by net profit per trip.";
    private bool _statusIsError;
    private bool _refreshingProfile;

    public TransportViewModel()
    {
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
        foreach (var id in AppServices.Catalog.Items.Keys.OrderBy(id => id, StringComparer.Ordinal).Take(300)) Items.Add(id);
        CalculateCommand = new RelayCommand(CalculateAsync);
        MarkTakenCommand = new RelayCommand(
            async () =>
            {
                var row = SelectedRow;
                if (row is null) return;
                await AppServices.MarkTakenAsync("trade", row.ItemId, row.NetProfit).ConfigureAwait(true);
                Status = $"Marked {row.ItemId} taken.";
            },
            _ => SelectedRow is not null);
        MarkPlacedCommand = new RelayCommand(
            async () =>
            {
                var row = SelectedRow;
                if (row is null) return;
                await AppServices.MarkPlacedAsync("trade", row.ItemId, row.NetProfit).ConfigureAwait(true);
                Status = $"Marked {row.ItemId} placed.";
            },
            _ => SelectedRow is not null);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RefreshProfileValues();
        // These caps belong to the active character, not to the view model: follow
        // header/detected switches the same way WatchlistViewModel follows them.
        AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);
        // Saving in the Profile tab also changes these caps without switching characters.
        AppServices.Sessions.CharacterUpdated += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);
    }

    /// <summary>Re-read the carry weight and budget owned by the active character.</summary>
    private void RefreshProfileValues()
    {
        var profile = AppServices.ActiveCharacter;
        if (profile is null) return;
        _refreshingProfile = true;
        try
        {
            CarryWeight = profile.CarryWeight;
            Budget = profile.Budget;
        }
        finally
        {
            _refreshingProfile = false;
        }
    }

    /// <summary>
    /// Edited caps belong to the active character: write them back and persist instead of
    /// keeping a detached copy that is lost on the next switch. Refresh assignments are
    /// suppressed so re-reading the profile does not write it straight back.
    /// </summary>
    private async void PersistProfileValue(Action<CharacterProfile> apply)
    {
        if (_refreshingProfile) return;
        var profile = AppServices.ActiveCharacter;
        if (profile is null) return;
        try
        {
            // Apply under the shared profile gate, save a detached snapshot, and keep
            // both under the save gate so a capture save cannot overwrite this edit.
            await ProfileStateAccess.SerializeSaveAsync(async () =>
            {
                var snapshot = ProfileStateAccess.SnapshotAfter(profile, () => apply(profile));
                await AppServices.Profiles.SaveCharacterAsync(snapshot).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(TransportViewModel), exception);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Cities { get; } = [];

    public ObservableCollection<string> Items { get; } = [];

    public ObservableCollection<TransportResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand CalculateCommand { get; }

    public ICommand MarkTakenCommand { get; }

    public ICommand MarkPlacedCommand { get; }

    public string FromCity { get => _fromCity; set => SetProperty(ref _fromCity, value); }

    public string ItemId { get => _itemId; set => SetProperty(ref _itemId, value); }

    public double CarryWeight
    {
        get => _carryWeight;
        set
        {
            if (!SetProperty(ref _carryWeight, value)) return;
            PersistProfileValue(profile => profile.CarryWeight = value);
        }
    }

    public double Budget
    {
        get => _budget;
        set
        {
            if (!SetProperty(ref _budget, value)) return;
            PersistProfileValue(profile => profile.Budget = value);
        }
    }

    public bool PostSellOrder { get => _postSellOrder; set => SetProperty(ref _postSellOrder, value); }

    public double TripHours { get => _tripHours; set => SetProperty(ref _tripHours, value); }

    public double RiskWeight { get => _riskWeight; set => SetProperty(ref _riskWeight, value); }

    public TransportResult? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value)) return;
            (MarkTakenCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkPlacedCommand as RelayCommand)?.RaiseCanExecuteChanged();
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

    private async Task CalculateAsync()
    {
        // DefaultLocations already contains "Black Market"; exclude it here so it is
        // appended exactly once, and never build a Black-Market-to-Black-Market route.
        var targets = Cities.Where(city => city != FromCity && city != "Black Market").ToList();
        if (!string.Equals(FromCity, "Black Market", StringComparison.Ordinal))
            targets.Add("Black Market");
        // One quote query for the origin and every destination, sliced in memory.
        var cities = targets.Concat([FromCity]).Distinct(StringComparer.Ordinal).ToArray();
        var pricesByCity = await SnapshotPrices.LoadByCityAsync(
            AppServices.Market, AppServices.Account.Server, [ItemId], cities).ConfigureAwait(true);
        var buyPrice = pricesByCity.GetValueOrDefault(MarketQuote.KeyFor(ItemId, FromCity, 1));
        var bmBuy = await SnapshotPrices.BuyOrderAsync(
            AppServices.Market, AppServices.Account.Server, ItemId, "Black Market").ConfigureAwait(true);
        var results = new List<TransportResult>();
        foreach (var target in targets)
        {
            var sellPrice = target == "Black Market"
                ? bmBuy
                : pricesByCity.GetValueOrDefault(MarketQuote.KeyFor(ItemId, target, 1));
            var route = new TransportRoute(
                FromCity, target, ItemId, buyPrice, sellPrice, 1, CarryWeight, Budget,
                AppServices.Premium, target != "Black Market" && PostSellOrder,
                TimeSpan.FromHours(Math.Max(0.01, TripHours)), RiskWeight);
            var result = TransportCalculator.Calculate(route);
            if (result.Quantity > 0) results.Add(result);
        }

        Rows.Clear();
        var hidden = 0;
        foreach (var result in results.OrderByDescending(result => result.NetProfit))
        {
            var capital = result.Quantity * (double) buyPrice;
            var candidate = new Opportunity("Transport", "haul", result.ItemId, result.To,
                result.NetProfit, capital > 0 ? result.NetProfit / capital * 100 : 0,
                result.SilverPerHour, result.RiskWeight, 2, DateTimeOffset.UtcNow, 1,
                (long) Math.Max(0, capital), RequiredWeight: result.Quantity);
            if (!AppServices.Doability.Evaluate(candidate, AppServices.ActiveCharacter ?? new CharacterProfile(), AppServices.ActiveCharacter?.Filters).Allowed)
            {
                hidden++;
                continue;
            }
            Rows.Add(result);
        }
        RowsView.Refresh();
        (MarkTakenCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (MarkPlacedCommand as RelayCommand)?.RaiseCanExecuteChanged();
        Status = $"{Rows.Count} routes · {ItemId}" + (hidden > 0 ? $" · {hidden} hidden" : "");
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
