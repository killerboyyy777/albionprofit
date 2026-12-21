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

public sealed class IslandViewModel : INotifyPropertyChanged
{
    /// <summary>Key used for the Island module's per-character channel and city overrides.</summary>
    private const string CalculatorName = "Island";

    private string _city = "Bridgewatch";
    private string _buyCity = "Bridgewatch";
    private string _sellCity = "Bridgewatch";
    private MarketChannel _buyChannel = MarketChannel.Instant;
    private MarketChannel _sellChannel = MarketChannel.Instant;
    private bool _premiumDoublesEarthworms;
    private bool _watered = true;
    private int _farmingSpec;
    private int _plots = 1;
    private int _focusPool = 30_000;
    private IslandResult? _selectedRow;
    private string _status = "Farm plots and pastures, ranked by daily profit.";
    private bool _statusIsError;
    private bool _hasMissingPrices;
    private string _missingPriceText = "";
    private bool _refreshingProfile;

    public IslandViewModel()
    {
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
        foreach (var channel in Enum.GetValues<MarketChannel>()) Channels.Add(channel);
        CalculateCommand = new RelayCommand(CalculateAsync);
        MarkTakenCommand = new RelayCommand(
            async () =>
            {
                var row = SelectedRow;
                if (row is null) return;
                await AppServices.MarkTakenAsync("island", row.ActivityId, row.ProfitPerDay).ConfigureAwait(true);
                Status = $"Marked {row.ActivityId} taken.";
            },
            _ => SelectedRow is not null);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RefreshProfileValues();
        // Plots, focus and farming spec are per character: follow header/detected
        // switches instead of keeping the character that happened to be active at start.
        AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);
        // Saving in the Profile tab changes these values without switching characters.
        AppServices.Sessions.CharacterUpdated += (_, _) => UiDispatch.BeginInvoke(RefreshProfileValues);
    }

    /// <summary>Re-read the island inputs owned by the active character.</summary>
    private void RefreshProfileValues()
    {
        var profile = AppServices.ActiveCharacter;
        _refreshingProfile = true;
        try
        {
            Plots = profile?.IslandSize ?? 1;
            FocusPool = profile?.FocusPool ?? 30_000;
            FarmingSpec = profile?.SpecLevels.GetValueOrDefault("island", 0) ?? 0;
            PremiumDoublesEarthworms = profile?.PremiumDoublesEarthworms ?? false;

            // An island is reachable only from its own city, so both trade legs default
            // to it. Per-character overrides win; channels come from the account default.
            var current = AppServices.ActiveCharacter;
            var cities = current is null
                ? CityPair.Default(City)
                : TradePreferences.IslandCities(current, CalculatorName, City);
            BuyCity = cities.Buy;
            SellCity = cities.Sell;
            var channels = current is null || AppServices.Account is null
                ? MarketChannelPair.Default
                : TradePreferences.Channels(current, AppServices.Account, CalculatorName);
            BuyChannel = channels.Buy;
            SellChannel = channels.Sell;
        }
        finally
        {
            _refreshingProfile = false;
        }
    }

    /// <summary>
    /// Edited island inputs belong to the active character: write them back and persist
    /// instead of keeping a detached copy that is lost on the next switch. Refresh
    /// assignments are suppressed so re-reading the profile does not write it straight back.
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
            CaptureLog.WriteError(typeof(IslandViewModel), exception);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Cities { get; } = [];

    /// <summary>Instant fill or posted order, offered for both trade legs.</summary>
    public ObservableCollection<MarketChannel> Channels { get; } = [];

    public ObservableCollection<IslandResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand CalculateCommand { get; }

    public ICommand MarkTakenCommand { get; }

    /// <summary>The island's host city. Trade legs default here unless overridden.</summary>
    public string City
    {
        get => _city;
        set
        {
            if (!SetProperty(ref _city, value) || _refreshingProfile) return;
            var current = AppServices.ActiveCharacter;
            var cities = current is null
                ? CityPair.Default(value)
                : TradePreferences.IslandCities(current, CalculatorName, value);
            BuyCity = cities.Buy;
            SellCity = cities.Sell;
        }
    }

    /// <summary>City whose asks/bids price the seeds and feed (the buy leg).</summary>
    public string BuyCity
    {
        get => _buyCity;
        set
        {
            if (!SetProperty(ref _buyCity, value) || _refreshingProfile) return;
            PersistTrade(cities => cities with { Buy = value }, null);
        }
    }

    /// <summary>City whose asks/bids price the harvest (the sell leg).</summary>
    public string SellCity
    {
        get => _sellCity;
        set
        {
            if (!SetProperty(ref _sellCity, value) || _refreshingProfile) return;
            PersistTrade(cities => cities with { Sell = value }, null);
        }
    }

    public MarketChannel BuyChannel
    {
        get => _buyChannel;
        set
        {
            if (!SetProperty(ref _buyChannel, value) || _refreshingProfile) return;
            PersistTrade(null, channels => channels with { Buy = value });
        }
    }

    public MarketChannel SellChannel
    {
        get => _sellChannel;
        set
        {
            if (!SetProperty(ref _sellChannel, value) || _refreshingProfile) return;
            PersistTrade(null, channels => channels with { Sell = value });
        }
    }

    /// <summary>
    /// Wiki prose says Premium gives 2 earthworms per seed; kept as a separate,
    /// default-off toggle because that prose is not backed by a game-data value.
    /// </summary>
    public bool PremiumDoublesEarthworms
    {
        get => _premiumDoublesEarthworms;
        set
        {
            if (SetProperty(ref _premiumDoublesEarthworms, value))
                PersistProfileValue(profile => profile.PremiumDoublesEarthworms = value);
        }
    }

    /// <summary>Store the active city/channel choice under the Island module key.</summary>
    private void PersistTrade(Func<CityPair, CityPair>? cities, Func<MarketChannelPair, MarketChannelPair>? channels)
    {
        PersistProfileValue(profile =>
        {
            if (cities is not null)
            {
                var current = TradePreferences.IslandCities(profile, CalculatorName, City);
                profile.CalculatorCities[CalculatorName] = cities(current);
            }
            if (channels is not null)
            {
                var current = AppServices.Account is null
                    ? MarketChannelPair.Default
                    : TradePreferences.Channels(profile, AppServices.Account, CalculatorName);
                profile.CalculatorChannels[CalculatorName] = channels(current);
            }
        });
    }

    public bool Watered { get => _watered; set => SetProperty(ref _watered, value); }

    public int FarmingSpec
    {
        get => _farmingSpec;
        set
        {
            if (!SetProperty(ref _farmingSpec, value)) return;
            // Zero means "not learned"; never persist it as a real spec level.
            PersistProfileValue(profile =>
            {
                if (value > 0) profile.SpecLevels["island"] = value;
                else profile.SpecLevels.Remove("island");
            });
        }
    }

    public int Plots
    {
        get => _plots;
        set
        {
            if (!SetProperty(ref _plots, value)) return;
            PersistProfileValue(profile => profile.IslandSize = value);
        }
    }

    public int FocusPool
    {
        get => _focusPool;
        set
        {
            if (!SetProperty(ref _focusPool, value)) return;
            PersistProfileValue(profile => profile.FocusPool = value);
        }
    }

    public IslandResult? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value)) return;
            (MarkTakenCommand as RelayCommand)?.RaiseCanExecuteChanged();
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

    /// <summary>True when an activity's seed or output price was unavailable on the last scan.</summary>
    public bool HasMissingPrices
    {
        get => _hasMissingPrices;
        private set => SetProperty(ref _hasMissingPrices, value);
    }

    /// <summary>Comma-separated ids of the seed/output prices that were unavailable.</summary>
    public string MissingPriceText
    {
        get => _missingPriceText;
        private set => SetProperty(ref _missingPriceText, value);
    }

    public void SetStatusError(string message)
    {
        Status = message;
        StatusIsError = true;
    }

    private async Task CalculateAsync()
    {
        var profile = AppServices.ActiveCharacter;
        var cities = profile is null
            ? CityPair.Default(City)
            : TradePreferences.IslandCities(profile, CalculatorName, City);
        var channels = profile is null || AppServices.Account is null
            ? MarketChannelPair.Default
            : TradePreferences.Channels(profile, AppServices.Account, CalculatorName);
        var (prices, sellPrices, missing) = await LoadTradePricesAsync(cities, channels).ConfigureAwait(true);

        HasMissingPrices = missing.Length > 0;
        MissingPriceText = string.Join(", ", missing);
        var results = IslandCatalog.Activities
            .Select(activity => IslandCalculator.Calculate(new IslandInput(
                activity.Id, City, Watered, FarmingSpec, Plots, FocusPool, prices,
                IslandCity: City, Premium: AppServices.Premium,
                BuyChannel: channels.Buy, SellChannel: channels.Sell,
                PremiumDoublesEarthworms: PremiumDoublesEarthworms, SellPrices: sellPrices)))
            .OrderByDescending(result => result.TotalIslandProfit)
            .ToArray();

        Rows.Clear();
        var hidden = 0;
        foreach (var result in results)
        {
            var candidate = new Opportunity("Island", "plot", result.ActivityId, result.OutputId,
                result.TotalIslandProfit, 0, result.ProfitPerDay / 24d, 1, 2, DateTimeOffset.UtcNow, 1,
                RequiredIslandSize: 1);
            if (!AppServices.Doability.Evaluate(candidate, AppServices.ActiveCharacter ?? new CharacterProfile(), AppServices.ActiveCharacter?.Filters).Allowed)
            {
                hidden++;
                continue;
            }
            Rows.Add(result);
        }
        RowsView.Refresh();
        (MarkTakenCommand as RelayCommand)?.RaiseCanExecuteChanged();
        var summary = $"{Rows.Count} activities · {City}" + (hidden > 0 ? $" · {hidden} hidden" : "");
        // A calculator that lacked a price returns a zero/false profit: never present it
        // as a real result. Surface the missing ids in the error status instead.
        if (HasMissingPrices)
            SetStatusError($"{summary} · profit hidden, missing prices: {MissingPriceText}");
        else
            Status = summary;
    }

    /// <summary>
    /// Load both sides of the order book for each trade leg and pick the price each leg
    /// actually trades at. Inputs use the buy city/channel, outputs the sell city/channel.
    /// </summary>
    private async Task<(IReadOnlyDictionary<string, long> Prices,
        IReadOnlyDictionary<string, long> SellPrices, string[] Missing)> LoadTradePricesAsync(
        CityPair cities, MarketChannelPair channels)
    {
        var server = AppServices.Account.Server;
        var activities = IslandCatalog.Activities;
        var inputIds = activities.Select(activity => activity.Id).Distinct(StringComparer.Ordinal).ToArray();
        // Animal goods (eggs/milk) and butchered meat are separate sales, so their ids
        // must be part of the price universe or their revenue is silently always zero.
        var outputIds = activities
            .SelectMany(activity => new[] { activity.OutputId, activity.ProductItemId, activity.MeatItemId })
            .Append(IslandCatalog.EarthwormItemId)
            .Where(id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.Ordinal).ToArray();
        var allIds = inputIds.Concat(outputIds).Distinct(StringComparer.Ordinal).ToArray();

        var buyAsks = await SnapshotPrices.LoadAsync(AppServices.Market, server, allIds, cities.Buy).ConfigureAwait(true);
        var buyBids = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, allIds, cities.Buy).ConfigureAwait(true);
        var sellAsks = await SnapshotPrices.LoadAsync(AppServices.Market, server, allIds, cities.Sell).ConfigureAwait(true);
        var sellBids = await SnapshotPrices.BuyOrdersAsync(AppServices.Market, server, allIds, cities.Sell).ConfigureAwait(true);

        var prices = new Dictionary<string, long>(StringComparer.Ordinal);
        var sellPrices = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var id in allIds)
        {
            var buyPrice = ChannelPricing.PriceFor(channels.Buy, true,
                buyAsks.GetValueOrDefault(id), buyBids.GetValueOrDefault(id));
            var sellPrice = ChannelPricing.PriceFor(channels.Sell, false,
                sellAsks.GetValueOrDefault(id), sellBids.GetValueOrDefault(id));
            sellPrices[id] = sellPrice;
            prices[id] = inputIds.Contains(id) ? buyPrice : sellPrice;
        }
        // Earthworms have no reliable live quote in every city; seed the documented
        // Europe default so the byproduct can still be valued on the sell leg.
        if (prices.TryGetValue(IslandCatalog.EarthwormItemId, out var worm) && worm <= 0)
        {
            prices[IslandCatalog.EarthwormItemId] = IslandCatalog.EarthwormPriceDefaultEurope;
            sellPrices[IslandCatalog.EarthwormItemId] = IslandCatalog.EarthwormPriceDefaultEurope;
        }

        var tradedIds = inputIds
            .Concat(activities.SelectMany(activity =>
                new[] { activity.OutputId, activity.ProductItemId, activity.MeatItemId })
                .Where(id => id.Length > 0));
        var missing = MissingPriceIds(tradedIds, prices, sellPrices);
        return (prices, sellPrices, missing);
    }

    /// <summary>
    /// An id is missing when either leg lacks a useable price. The buy leg prices
    /// seeds/feed, but offspring revenue is priced from <paramref name="sellPrices"/>:
    /// a zero sell price must hide the profit just like a missing buy price.
    /// </summary>
    public static string[] MissingPriceIds(IEnumerable<string> ids,
        IReadOnlyDictionary<string, long> prices, IReadOnlyDictionary<string, long> sellPrices) =>
        ids.Distinct(StringComparer.Ordinal)
            .Where(id => (!prices.TryGetValue(id, out var price) || price <= 0)
                         || (!sellPrices.TryGetValue(id, out var sellPrice) || sellPrice <= 0))
            .ToArray();

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
