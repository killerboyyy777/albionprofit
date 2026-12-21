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
    private const string ModuleKey = "Transport";
    private const string AllTargets = "All (ranked)";

    private string _buyCity = "Bridgewatch";
    private string _sellCity = AllTargets;
    private MarketChannel _buyChannel = MarketChannel.Instant;
    private MarketChannel _sellChannel = MarketChannel.Instant;
    private string _itemId = "T4_CLOTH";
    private string _mountPreset = "None";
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
        foreach (var city in AodpOptions.DefaultLocations)
        {
            Cities.Add(city);
            BuyCities.Add(city);
            SellCities.Add(city);
        }
        SellCities.Add(AllTargets);
        foreach (var channel in new[] { MarketChannel.Instant, MarketChannel.Order }) Channels.Add(channel);
        foreach (var preset in CarryCapacity.Mounts.Keys) MountPresets.Add(preset);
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
            TripHours = profile.TripHours;
            RiskWeight = profile.RiskWeight;
            BuyCity = TradePreferences.Cities(profile, ModuleKey).Buy;
            SellCity = TradePreferences.Cities(profile, ModuleKey).Sell;
            var channels = TradePreferences.Channels(profile, AppServices.Account, ModuleKey);
            BuyChannel = channels.Buy;
            SellChannel = channels.Sell;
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

    /// <summary>Persist a per-calculator trade preference without touching the caps.</summary>
    private void PersistTradePreference(Action<CharacterProfile> apply)
    {
        if (_refreshingProfile) return;
        PersistProfileValue(apply);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Cities { get; } = [];

    public ObservableCollection<string> BuyCities { get; } = [];

    public ObservableCollection<string> SellCities { get; } = [];

    public ObservableCollection<MarketChannel> Channels { get; } = [];

    public ObservableCollection<string> MountPresets { get; } = [];

    public ObservableCollection<string> Items { get; } = [];

    public ObservableCollection<TransportResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand CalculateCommand { get; }

    public ICommand MarkTakenCommand { get; }

    public ICommand MarkPlacedCommand { get; }

    /// <summary>Source (buy) city.</summary>
    public string BuyCity
    {
        get => _buyCity;
        set
        {
            if (!SetProperty(ref _buyCity, value)) return;
            PersistTradePreference(profile => profile.CalculatorCities[ModuleKey] = new CityPair(value, _sellCity));
        }
    }

    /// <summary>Target (sell) city; "All (ranked)" keeps the original multi-target scan.</summary>
    public string SellCity
    {
        get => _sellCity;
        set
        {
            if (!SetProperty(ref _sellCity, value)) return;
            PersistTradePreference(profile => profile.CalculatorCities[ModuleKey] = new CityPair(_buyCity, value));
        }
    }

    public MarketChannel BuyChannel
    {
        get => _buyChannel;
        set
        {
            if (!SetProperty(ref _buyChannel, value)) return;
            PersistTradePreference(profile => profile.CalculatorChannels[ModuleKey] = new MarketChannelPair(value, _sellChannel));
        }
    }

    public MarketChannel SellChannel
    {
        get => _sellChannel;
        set
        {
            if (!SetProperty(ref _sellChannel, value)) return;
            PersistTradePreference(profile => profile.CalculatorChannels[ModuleKey] = new MarketChannelPair(_buyChannel, value));
        }
    }

    /// <summary>Legacy alias for the source city.</summary>
    public string FromCity { get => _buyCity; set => BuyCity = value; }

    public string ItemId { get => _itemId; set => SetProperty(ref _itemId, value); }

    /// <summary>Mount preset: capacity = base 50 kg + bag + mount.</summary>
    public string MountPreset
    {
        get => _mountPreset;
        set
        {
            if (!SetProperty(ref _mountPreset, value)) return;
            CarryWeight = CarryCapacity.BaseKg + CarryCapacity.For(value);
        }
    }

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

    /// <summary>Hours per haul; persisted so the optimizer prices the same trip as the tab.</summary>
    public double TripHours
    {
        get => _tripHours;
        set
        {
            if (SetProperty(ref _tripHours, value))
                PersistProfileValue(profile => profile.TripHours = value);
        }
    }

    /// <summary>Risk weight of a haul; persisted so the optimizer scores the same risk.</summary>
    public double RiskWeight
    {
        get => _riskWeight;
        set
        {
            if (SetProperty(ref _riskWeight, value))
                PersistProfileValue(profile => profile.RiskWeight = value);
        }
    }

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
        // The editable caps CarryWeight, Budget and the gesture/city choices all
        // feed the same calculator; the unit weight now comes from the dataset.
        // A single target city narrows the scan; the default keeps the ranked scan.
        var targets = string.Equals(SellCity, AllTargets, StringComparison.Ordinal)
            ? Cities.Where(city => city != BuyCity && city != "Black Market").ToList()
            : [SellCity];
        if (!string.Equals(BuyCity, "Black Market", StringComparison.Ordinal)
            && !targets.Contains("Black Market", StringComparer.Ordinal))
            targets.Add("Black Market");
        // One quote query for the origin and every destination, sliced in memory.
        var cities = targets.Concat([BuyCity]).Distinct(StringComparer.Ordinal).ToArray();
        var pricesByCity = await SnapshotPrices.LoadByCityAsync(
            AppServices.Market, AppServices.Account.Server, [ItemId], cities).ConfigureAwait(true);

        // Real unit weight from the dataset's @weight, not a guessed value of one.
        var weightPerUnit = ItemWeights.KgPerUnit(ItemId);
        // Captured trades give an actual cost basis where available; otherwise we
        // label the result as a snapshot estimate.
        var character = AppServices.ActiveCharacter?.Name ?? "";
        var actual = character.Length == 0
            ? []
            : await AppServices.ActualTrades.ListAsync(character, ItemId).ConfigureAwait(true);
        var tradeBasis = ActualCostBasis.From(actual);
        var buyAsk = pricesByCity.GetValueOrDefault(MarketQuote.KeyFor(ItemId, BuyCity, 1));
        var buyBid = await SnapshotPrices.BuyOrderAsync(
            AppServices.Market, AppServices.Account.Server, ItemId, BuyCity).ConfigureAwait(true);
        var buyPrice = ChannelPricing.PriceFor(BuyChannel, true, buyAsk, buyBid);
        // A recorded real buy prices the haul; the shared helper supplies both the
        // fee-net figure and a label that says what "actual" means here.
        var basis = tradeBasis.HasBuy ? ActualProfitBasis.HaulLabel : "snapshot estimate";
        if (tradeBasis.HasBuy)
            buyPrice = (long) Math.Round(tradeBasis.BuyPrice!.Value, MidpointRounding.AwayFromZero);
        var taxRate = TaxResolver.RateFor(AppServices.Premium, AppServices.Account.DefaultTaxRate);

        var results = new List<TransportResult>();
        foreach (var target in targets)
        {
            if (string.Equals(target, BuyCity, StringComparison.Ordinal)) continue;
            long sellPrice;
            if (string.Equals(target, "Black Market", StringComparison.Ordinal))
            {
                // Black Market has no posted orders: fill its standing buy order.
                sellPrice = await SnapshotPrices.BuyOrderAsync(
                    AppServices.Market, AppServices.Account.Server, ItemId, "Black Market").ConfigureAwait(true);
            }
            else
            {
                var ask = pricesByCity.GetValueOrDefault(MarketQuote.KeyFor(ItemId, target, 1));
                var bid = await SnapshotPrices.BuyOrderAsync(
                    AppServices.Market, AppServices.Account.Server, ItemId, target).ConfigureAwait(true);
                // Instant exit fills the best buy order (BuyPriceMax); posting a sell
                // order competes with the lowest ask (SellPriceMin), as FlipScanner does.
                sellPrice = ChannelPricing.PriceFor(SellChannel, false, ask, bid);
            }

            var route = new TransportRoute(
                BuyCity, target, ItemId, buyPrice, sellPrice, weightPerUnit, CarryWeight, Budget,
                AppServices.Premium, SellChannel == MarketChannel.Order,
                TimeSpan.FromHours(Math.Max(0.01, TripHours)), RiskWeight,
                BuyChannel: BuyChannel, SellChannel: SellChannel, TaxRate: taxRate);
            var result = TransportCalculator.Calculate(route) with { Basis = basis };
            // A whole-order rounding loss keeps Quantity=1 but carries a reject reason;
            // without a column for it the grid would show only a confusing negative Net.
            if (result.Quantity > 0 && result.RejectReason.Length == 0) results.Add(result);
        }

        Rows.Clear();
        var hidden = 0;
        foreach (var result in results.OrderByDescending(result => result.NetProfit))
        {
            var capital = result.Quantity * (double)buyPrice;
            var candidate = new Opportunity("Transport", "haul", result.ItemId, result.To,
                result.NetProfit, capital > 0 ? result.NetProfit / capital * 100 : 0,
                result.SilverPerHour, result.RiskWeight, 2, DateTimeOffset.UtcNow, 1,
                (long) Math.Max(0, capital), RequiredWeight: result.RequiredWeight,
                ActualProfit: ActualProfitBasis.Haul(tradeBasis, result.SellPrice, result.Quantity,
                    result.BuyChannel, result.SellChannel, taxRate)?.Profit,
                ProfitBasis: basis);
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
        Status = $"{Rows.Count} routes · {ItemId} · {weightPerUnit:0.00} kg/unit · {basis}" +
                 (hidden > 0 ? $" · {hidden} hidden" : "");
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
