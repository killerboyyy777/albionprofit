using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class LaborersViewModel : INotifyPropertyChanged
{
    private const string ModuleKey = "Laborers";

    private int _tier = 4;
    private string _buyCity = "Bridgewatch";
    private string _sellCity = "Bridgewatch";
    private MarketChannel _buyChannel = MarketChannel.Instant;
    private MarketChannel _sellChannel = MarketChannel.Instant;
    private double _resourcesPerDay = 500;
    private int _laborersPerHouse = 4;
    private int _houses = 2;
    // Legacy invented upkeep: kept for the historical estimate only, unused by the
    // sourced model. Default zero so it can no longer invent a cost.
    private double _legacyUpkeep;
    private double _bedHappiness;
    private double _tableHappiness;
    private double _trophyHappiness;
    private int _houseTier = 4;
    private bool _guildHall;
    private bool _postJournal;
    private bool _premium;
    private string _status = "Ranked laborer profits using journal prices from the snapshot.";
    private bool _statusIsError;

    public LaborersViewModel()
    {
        foreach (var city in AodpOptions.DefaultLocations)
        {
            Cities.Add(city);
            BuyCities.Add(city);
            SellCities.Add(city);
        }
        foreach (var tier in new[] { 2, 3, 4, 5, 6, 7, 8 })
        {
            Tiers.Add(tier);
            HouseTiers.Add(tier);
        }
        foreach (var channel in new[] { MarketChannel.Instant, MarketChannel.Order }) Channels.Add(channel);
        RefreshTradePreferences();
        CalculateCommand = new RelayCommand(Calculate);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        Calculate();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<int> Tiers { get; } = [];

    public ObservableCollection<int> HouseTiers { get; } = [];

    public ObservableCollection<string> Cities { get; } = [];

    public ObservableCollection<string> BuyCities { get; } = [];

    public ObservableCollection<string> SellCities { get; } = [];

    public ObservableCollection<MarketChannel> Channels { get; } = [];

    public ObservableCollection<LaborerResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand CalculateCommand { get; }

    public int Tier { get => _tier; set => SetProperty(ref _tier, value); }

    /// <summary>City where empty journals are bought (snapshot estimate basis).</summary>
    public string City { get => _buyCity; set => SetProperty(ref _buyCity, value); }

    public string BuyCity
    {
        get => _buyCity;
        set
        {
            if (!SetProperty(ref _buyCity, value)) return;
            PersistTradePreference(profile => profile.CalculatorCities[ModuleKey] = new CityPair(value, _sellCity));
        }
    }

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

    public double ResourcesPerDay { get => _resourcesPerDay; set => SetProperty(ref _resourcesPerDay, value); }

    public int LaborersPerHouse { get => _laborersPerHouse; set => SetProperty(ref _laborersPerHouse, value); }

    public int Houses { get => _houses; set => SetProperty(ref _houses, value); }

    /// <summary>Legacy invented upkeep, shown only as an explicitly labelled assumption.</summary>
    public double Upkeep { get => _legacyUpkeep; set => SetProperty(ref _legacyUpkeep, value); }

    public double BedHappiness { get => _bedHappiness; set => SetProperty(ref _bedHappiness, value); }

    public double TableHappiness { get => _tableHappiness; set => SetProperty(ref _tableHappiness, value); }

    public double TrophyHappiness { get => _trophyHappiness; set => SetProperty(ref _trophyHappiness, value); }

    public int HouseTier { get => _houseTier; set => SetProperty(ref _houseTier, value); }

    public bool GuildHall { get => _guildHall; set => SetProperty(ref _guildHall, value); }

    public bool PostJournal { get => _postJournal; set => SetProperty(ref _postJournal, value); }

    public bool Premium { get => _premium; set => SetProperty(ref _premium, value); }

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

    /// <summary>Re-read the buy/sell cities and channels owned by the active character.</summary>
    private void RefreshTradePreferences()
    {
        var profile = AppServices.ActiveCharacter;
        if (profile is null) return;
        var cities = TradePreferences.Cities(profile, ModuleKey);
        _buyCity = cities.Buy;
        _sellCity = cities.Sell;
        var channels = TradePreferences.Channels(profile, AppServices.Account, ModuleKey);
        _buyChannel = channels.Buy;
        _sellChannel = channels.Sell;
        _premium = AppServices.Premium;
    }

    /// <summary>Store the edited trade preference on the active character.</summary>
    private async void PersistTradePreference(Action<CharacterProfile> apply)
    {
        var profile = AppServices.ActiveCharacter;
        if (profile is null) return;
        try
        {
            await ProfileStateAccess.SerializeSaveAsync(async () =>
            {
                var snapshot = ProfileStateAccess.SnapshotAfter(profile, () => apply(profile));
                await AppServices.Profiles.SaveCharacterAsync(snapshot).ConfigureAwait(false);
            }).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(LaborersViewModel), exception);
        }
    }

    private void Calculate()
    {
        var results = AppServices.CraftCatalog.JournalBranchIds.Values
            .Select(branch => LaborerCalculator.Calculate(new LaborerInput(
                 branch, Tier, ResourcesPerDay, LaborersPerHouse, Houses, Upkeep, BuyCity,
                 BedHappiness, TableHappiness, TrophyHappiness, HouseTier, GuildHall,
                 PostJournal || SellChannel == MarketChannel.Order, Premium,
                  AppServices.Account.DefaultTaxRate), AppServices.CraftCatalog))
            .OrderByDescending(result => result.SourcedTotalProfit)
            .ToArray();

        Rows.Clear();
        foreach (var result in results) Rows.Add(result);
        RowsView.Refresh();
        Status = $"{results.Length} laborer types · T{Tier} · buy {BuyCity} → sell {SellCity} · " +
                 $"{BuyChannel}/{SellChannel} · estimated from journal prices";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
