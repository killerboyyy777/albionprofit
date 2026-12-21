using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.Profile;

public sealed class CategorySetting
{
    public string Category { get; set; } = "";

    public int TierCap { get; set; } = 8;

    public int EnchantCap { get; set; } = 3;

    public int SpecLevel { get; set; }

    public int LaborerCount { get; set; }
}

/// <summary>One calculator's editable channel/city row on the Profile tab.</summary>
public sealed class CalculatorTradeSetting : INotifyPropertyChanged
{
    private string _calculator = "";
    private string _hint = "";
    private MarketChannel _buyChannel = MarketChannel.Instant;
    private MarketChannel _sellChannel = MarketChannel.Instant;
    private string _buyCity = "";
    private string _sellCity = "";

    public string Calculator
    {
        get => _calculator;
        set => Set(ref _calculator, value);
    }

    public string Hint
    {
        get => _hint;
        set => Set(ref _hint, value);
    }

    public MarketChannel BuyChannel
    {
        get => _buyChannel;
        set { if (Set(ref _buyChannel, value)) IsDirty = true; }
    }

    public MarketChannel SellChannel
    {
        get => _sellChannel;
        set { if (Set(ref _sellChannel, value)) IsDirty = true; }
    }

    public string BuyCity
    {
        get => _buyCity;
        set { if (Set(ref _buyCity, value)) IsDirty = true; }
    }

    public string SellCity
    {
        get => _sellCity;
        set { if (Set(ref _sellCity, value)) IsDirty = true; }
    }

    /// <summary>True when this row was edited on the Profile tab since it was loaded.</summary>
    internal bool IsDirty { get; private set; }

    internal void ClearDirty() => IsDirty = false;

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public sealed class ProfileViewModel : INotifyPropertyChanged
{
    /// <summary>Calculator keys shared with the module catalog and the calculator views.</summary>
    public static readonly string[] TradeCalculators =
        ["Flipper", "Black Market", "Sniper", "Crafting", "Refining", "Cooking",
         "Enchanting", "Laborers", "Island", "Transport"];

    private readonly ProfileStore _store;
    private readonly IGameinfoIdentityResolver? _identityResolver;
    private readonly Func<ActualTradeStore> _actualTrades;
    private CharacterProfile? _activeCharacter;
    private string _newCharacterName = "";
    private string _statusMessage = "";
    private string _newTradeItemId = "";
    private string _newTradeSide = "buy";
    private string _newTradeCity = "";
    private long _newTradeQuantity = 1;
    private long _newTradeUnitPrice;
    private MarketChannel _newTradeChannel = MarketChannel.Instant;

    public ProfileViewModel(
        ProfileStore store,
        ProfileState state,
        IGameinfoIdentityResolver? identityResolver = null,
        Func<ActualTradeStore>? actualTrades = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _identityResolver = identityResolver;
        // Default to the app singleton; tests inject a store in a temporary file.
        _actualTrades = actualTrades ?? (() => AppServices.ActualTrades);
        Account = state.Account;

        // Share the store's list so runtime-added characters are visible everywhere.
        Characters = state.Characters;
        SetActiveCharacter(state.Active, persist: false);

        SaveCommand = new RelayCommand(SaveAsync);
        AddCharacterCommand = new RelayCommand(AddCharacterAsync);
        ResolveIdentityCommand = new RelayCommand(ResolveIdentityAsync,
            _ => ActiveCharacter is not null && _identityResolver is not null);
        AddActualTradeCommand = new RelayCommand(AddActualTradeAsync);
        RefreshActualTradesCommand = new RelayCommand(RefreshActualTradesAsync);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public AccountSettings Account { get; }

    /// <summary>Server with a side effect: the AODP, snapshot and alert services follow it.</summary>
    public string Server
    {
        get => Account.Server;
        set
        {
            if (!AodpOptions.IsValidServer(value))
            {
                StatusMessage = "Server must be a host label such as europe, americas or asia.";
                OnPropertyChanged(nameof(Server)); // reset the binding to the stored value
                return;
            }
            var normalized = value!.Trim().ToLowerInvariant();
            if (string.Equals(Account.Server, normalized, StringComparison.Ordinal)) return;
            Account.Server = normalized;
            OnPropertyChanged(nameof(Server));
            _ = AppServices.RebindServerAsync(normalized);
        }
    }

    public ObservableCollection<CharacterProfile> Characters { get; }

    public ObservableCollection<CategorySetting> Categories { get; } = [];

    /// <summary>Global default buy/sell channels live on the account, not on a character.</summary>
    public ObservableCollection<CalculatorTradeSetting> CalculatorTrades { get; } = [];

    /// <summary>Short, most-recent-first view of manual trades for the active character/item.</summary>
    public ObservableCollection<ActualTrade> RecentActualTrades { get; } = [];

    public IReadOnlyList<MarketChannel> ChannelOptions { get; } = Enum.GetValues<MarketChannel>();

    public IReadOnlyList<string> SideOptions { get; } = ["buy", "sell"];

    public MarketChannel GlobalBuyChannel
    {
        get => Account.Channels.Buy;
        set
        {
            if (Account.Channels.Buy == value) return;
            var previous = Account.Channels;
            Account.Channels = new MarketChannelPair(value, previous.Sell);
            OnPropertyChanged();
            FollowGlobalChannelChange(previous);
        }
    }

    public MarketChannel GlobalSellChannel
    {
        get => Account.Channels.Sell;
        set
        {
            if (Account.Channels.Sell == value) return;
            var previous = Account.Channels;
            Account.Channels = new MarketChannelPair(previous.Buy, value);
            OnPropertyChanged();
            FollowGlobalChannelChange(previous);
        }
    }

    public CharacterProfile? ActiveCharacter
    {
        get => _activeCharacter;
        set => SetActiveCharacter(value, persist: true);
    }

    /// <summary>Used by the session tracker to sync the header without re-switching.</summary>
    public void SetActiveSilently(CharacterProfile? character) => SetActiveCharacter(character, persist: false);

    /// <summary>
    /// "Only show what I can do" gate. Every doability caller passes
    /// <see cref="CharacterProfile.Filters"/> to Evaluate, which never reads
    /// <see cref="CharacterProfile.OnlyAffordable"/> in that case. Drive Filters.Master
    /// so the existing per-character criteria actually apply, and keep the legacy flag
    /// in step for profiles saved by older builds.
    /// </summary>
    public bool OnlyShowWhatICanDo
    {
        get => ActiveCharacter?.Filters.Master ?? false;
        set
        {
            var character = ActiveCharacter;
            if (character is null) return;
            if (character.Filters.Master == value && character.OnlyAffordable == value
                && (!value || character.Filters.Affordability)) return;
            character.Filters.Master = value;
            // Affordability is the criterion this switch has always stood for; keep it
            // on when the gate opens so the switch works without a second toggle.
            if (value) character.Filters.Affordability = true;
            character.OnlyAffordable = value;
            OnPropertyChanged();
            // The Advanced "Master"/"Affordability" checkboxes read the same flags.
            OnPropertyChanged(nameof(ActiveCharacter));
        }
    }

    public string NewCharacterName
    {
        get => _newCharacterName;
        set => SetProperty(ref _newCharacterName, value);
    }

    public string MaterialsJson
    {
        get => ProfileStateAccess.Read(() =>
            JsonSerializer.Serialize(ActiveCharacter?.MaterialsOnHand
                                     ?? new Dictionary<string, long>(StringComparer.Ordinal)));
        set
        {
            var active = ActiveCharacter;
            if (active is null) return;
            try
            {
                var materials = JsonSerializer.Deserialize<Dictionary<string, long>>(value)
                                ?? new Dictionary<string, long>(StringComparer.Ordinal);
                ProfileStateAccess.Apply(() => active.MaterialsOnHand = materials);
            }
            catch (JsonException)
            {
                StatusMessage = "Materials entry must be a JSON object of item id to amount.";
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    // ---- Manual actual trade entry ----

    public string NewTradeItemId
    {
        get => _newTradeItemId;
        set => SetProperty(ref _newTradeItemId, value);
    }

    public string NewTradeSide
    {
        get => _newTradeSide;
        set => SetProperty(ref _newTradeSide, value);
    }

    public long NewTradeQuantity
    {
        get => _newTradeQuantity;
        set => SetProperty(ref _newTradeQuantity, value);
    }

    public long NewTradeUnitPrice
    {
        get => _newTradeUnitPrice;
        set => SetProperty(ref _newTradeUnitPrice, value);
    }

    /// <summary>Empty falls back to the active character's city when the trade is recorded.</summary>
    public string NewTradeCity
    {
        get => _newTradeCity;
        set => SetProperty(ref _newTradeCity, value);
    }

    public MarketChannel NewTradeChannel
    {
        get => _newTradeChannel;
        set => SetProperty(ref _newTradeChannel, value);
    }

    public ICommand SaveCommand { get; }

    public ICommand AddCharacterCommand { get; }

    public ICommand ResolveIdentityCommand { get; }

    public ICommand AddActualTradeCommand { get; }

    public ICommand RefreshActualTradesCommand { get; }

    private CharacterSessionTracker? _updatesSource;

    /// <summary>
    /// Subscribes to the profile-save notification. This view model is constructed
    /// before the session tracker in startup, so the hook is (re)attached whenever a
    /// character becomes active and again before a save.
    /// </summary>
    internal void AttachCharacterUpdates()
    {
        var tracker = AppServices.Sessions;
        if (ReferenceEquals(tracker, _updatesSource)) return;
        if (_updatesSource is not null) _updatesSource.CharacterUpdated -= OnCharacterUpdated;
        _updatesSource = tracker;
        if (tracker is not null) tracker.CharacterUpdated += OnCharacterUpdated;
    }

    private void OnCharacterUpdated(object? sender, EventArgs e)
    {
        // A save from another tab may have changed this character's overrides. Re-read
        // them so this tab's next Save cannot write stale rows over them, while
        // keeping rows the user is editing right now.
        var character = _activeCharacter;
        if (character is null) return;
        UiDispatch.Invoke(() =>
        {
            if (!ReferenceEquals(_activeCharacter, character)) return;
            var edited = CalculatorTrades.Where(row => row.IsDirty)
                .ToDictionary(row => row.Calculator, StringComparer.Ordinal);
            RefreshCalculatorTrades();
            foreach (var row in CalculatorTrades)
            {
                if (!edited.TryGetValue(row.Calculator, out var previous)) continue;
                row.BuyChannel = previous.BuyChannel;
                row.SellChannel = previous.SellChannel;
                row.BuyCity = previous.BuyCity;
                row.SellCity = previous.SellCity;
            }
        });
    }

    private void SetActiveCharacter(CharacterProfile? character, bool persist)
    {
        AttachCharacterUpdates();
        if (ReferenceEquals(_activeCharacter, character)) return;
        _activeCharacter = character;
        UiDispatch.Invoke(() =>
        {
            OnPropertyChanged(nameof(ActiveCharacter));
            OnPropertyChanged(nameof(MaterialsJson)); // repopulate the editor for the new character
            RefreshCategories();
            RefreshCalculatorTrades();
            NewTradeCity = character?.City ?? "";
            // Session tracker can switch from a capture thread; start the observable
            // refresh on the dispatcher so the collection is only touched on the UI thread.
            _ = RefreshActualTradesAsync();
        });
        if (persist && character is not null)
            _ = AppServices.Sessions.ManualSwitchAsync(character.Name);
    }

    private void RefreshCategories()
    {
        Categories.Clear();
        if (_activeCharacter is null) return;
        foreach (var category in CharacterProfile.Categories)
        {
            Categories.Add(new CategorySetting
            {
                Category = category,
                TierCap = _activeCharacter.TierCaps.GetValueOrDefault(category, 8),
                EnchantCap = _activeCharacter.EnchantCaps.GetValueOrDefault(category, 3),
                SpecLevel = _activeCharacter.SpecLevels.GetValueOrDefault(category, 0),
                LaborerCount = _activeCharacter.LaborerCounts.GetValueOrDefault(category, 0)
            });
        }
    }

    private void RefreshCalculatorTrades()
    {
        CalculatorTrades.Clear();
        var character = _activeCharacter;
        if (character is null) return;
        foreach (var key in TradeCalculators)
        {
            var channels = TradePreferences.Channels(character, Account, key);
            var cities = key == "Island"
                ? TradePreferences.IslandCities(character, key, character.City)
                : TradePreferences.Cities(character, key);
            var row = new CalculatorTradeSetting
            {
                Calculator = key,
                BuyChannel = channels.Buy,
                SellChannel = channels.Sell,
                BuyCity = cities.Buy,
                SellCity = cities.Sell,
                Hint = key == "Island"
                    ? "The island starts from its own city by default."
                    : $"Defaults to {character.City}."
            };
            // Loading a row is not an edit: Save must not write a stale row back over
            // an override another tab made after this one was last refreshed.
            row.ClearDirty();
            CalculatorTrades.Add(row);
        }
    }

    /// <summary>
    /// A global channel edit only moves rows that were still following the old global
    /// value; explicit per-character overrides stay untouched.
    /// </summary>
    private void FollowGlobalChannelChange(MarketChannelPair previous)
    {
        var current = Account.Channels;
        foreach (var row in CalculatorTrades)
        {
            if (row.BuyChannel == previous.Buy && row.SellChannel == previous.Sell)
            {
                row.BuyChannel = current.Buy;
                row.SellChannel = current.Sell;
            }
        }
    }

    /// <summary>
    /// Copies the edited rows into a character's override dictionaries. A row still
    /// matching its default has its key removed, so later global or character changes
    /// keep applying instead of being frozen by a written-out default. SaveAsync applies
    /// this under the profile gate to both the live character and the snapshot it saves.
    /// </summary>
    public void ApplyTradePreferenceOverrides(CharacterProfile character)
    {
        ArgumentNullException.ThrowIfNull(character);
        character.CalculatorChannels ??= new Dictionary<string, MarketChannelPair>(StringComparer.Ordinal);
        character.CalculatorCities ??= new Dictionary<string, CityPair>(StringComparer.Ordinal);
        var global = Account.Channels;
        // Island reaches its own city; here that is the character's island city field.
        var defaultCities = CityPair.Default(character.City);
        // Only rows edited on this tab may change the character. Untouched rows are
        // stale views of whatever another tab last saved, and writing them back would
        // silently undo that tab's overrides.
        foreach (var row in CalculatorTrades.Where(row => row.IsDirty))
        {
            var channels = new MarketChannelPair(row.BuyChannel, row.SellChannel);
            if (channels == global) character.CalculatorChannels.Remove(row.Calculator);
            else character.CalculatorChannels[row.Calculator] = channels;

            var cities = new CityPair(row.BuyCity ?? "", row.SellCity ?? "");
            if (cities == defaultCities) character.CalculatorCities.Remove(row.Calculator);
            else character.CalculatorCities[row.Calculator] = cities;
        }
    }

    public async Task AddActualTradeAsync()
    {
        var character = ActiveCharacter;
        if (character is null)
        {
            StatusMessage = "Add a character before recording an actual trade.";
            return;
        }

        var itemId = NewTradeItemId.Trim();
        if (itemId.Length == 0)
        {
            StatusMessage = "Enter an item id to record an actual trade.";
            return;
        }
        var side = (NewTradeSide ?? "").Trim().ToLowerInvariant();
        if (side is not ("buy" or "sell"))
        {
            StatusMessage = "Trade side must be buy or sell.";
            return;
        }
        if (NewTradeQuantity <= 0)
        {
            StatusMessage = "Quantity must be greater than zero.";
            return;
        }
        if (NewTradeUnitPrice <= 0)
        {
            StatusMessage = "Unit price must be greater than zero.";
            return;
        }

        var city = string.IsNullOrWhiteSpace(NewTradeCity) ? character.City : NewTradeCity.Trim();
        var trade = new ActualTrade(0, DateTimeOffset.UtcNow, character.Name, itemId, side,
            NewTradeQuantity, NewTradeUnitPrice, city, NewTradeChannel, "manual");
        try
        {
            await _actualTrades().AddAsync(trade).ConfigureAwait(true);
            StatusMessage = $"Recorded {side} {NewTradeQuantity} × {itemId} @ {NewTradeUnitPrice} ({city}).";
            await RefreshActualTradesAsync().ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            StatusMessage = $"Could not record trade: {exception.Message}";
        }
    }

    public async Task RefreshActualTradesAsync()
    {
        RecentActualTrades.Clear();
        var character = ActiveCharacter;
        var itemId = NewTradeItemId.Trim();
        if (character is null || itemId.Length == 0) return;
        try
        {
            var trades = await _actualTrades().ListAsync(character.Name, itemId).ConfigureAwait(true);
            foreach (var trade in trades.Take(8))
                RecentActualTrades.Add(trade);
        }
        catch (Exception)
        {
            // Showing recent trades is optional; a failed read must not hide the add result.
        }
    }

    public async Task SwitchAsync(string name)
    {
        // Persisting the active character is not enough: the live session and every
        // later journal stamp must follow the switch too.
        await AppServices.Sessions.ManualSwitchAsync(name).ConfigureAwait(true);
        // Capture can refuse a manual switch. In that case neither the persisted
        // profile nor the visible selection may move to the refused character.
        if (!string.Equals(AppServices.Sessions.CurrentCharacter, name, StringComparison.Ordinal))
        {
            StatusMessage = $"Could not switch to {name} while capture is active.";
            return;
        }
        await _store.SetActiveAsync(name).ConfigureAwait(true);
        var character = ProfileStateAccess.Read(() => Characters.FirstOrDefault(c =>
            string.Equals(c.Name, name, StringComparison.Ordinal)));
        if (character is not null && !ReferenceEquals(_activeCharacter, character)) SetActiveCharacter(character, false);
        StatusMessage = $"Active character: {name}";
    }

    private async Task SaveAsync()
    {
        AttachCharacterUpdates();
        var character = _activeCharacter;
        if (character is null) return;
        // Apply every edit under the shared profile gate, then persist a detached copy.
        // Both run under the save gate so a capture snapshot taken earlier cannot
        // overwrite these TierCaps/Spec edits with a stale whole-row upsert.
        await ProfileStateAccess.SerializeSaveAsync(async () =>
        {
            var snapshot = ProfileStateAccess.SnapshotAfter(character, () =>
            {
                foreach (var setting in Categories)
                {
                    character.TierCaps[setting.Category] = setting.TierCap;
                    character.EnchantCaps[setting.Category] = setting.EnchantCap;
                    // Zero means "not learned"; writing it as a real level would make the
                    // hot set treat every category as unlearned and skip every item.
                    if (setting.SpecLevel > 0)
                        character.SpecLevels[setting.Category] = setting.SpecLevel;
                    else
                        character.SpecLevels.Remove(setting.Category);
                    character.LaborerCounts[setting.Category] = setting.LaborerCount;
                }
                ApplyTradePreferenceOverrides(character);
            });
            // The shared clone helper does not carry the per-calculator dictionaries.
            // Copy them off the live character (including keys the Profile tab does not
            // edit) so the whole-row upsert does not silently drop saved overrides.
            ProfileStateAccess.Apply(() =>
            {
                snapshot.CalculatorChannels = new Dictionary<string, MarketChannelPair>(
                    character.CalculatorChannels, StringComparer.Ordinal);
                snapshot.CalculatorCities = new Dictionary<string, CityPair>(
                    character.CalculatorCities, StringComparer.Ordinal);
            });

            await _store.SaveAccountAsync(Account).ConfigureAwait(true);
            await _store.SaveCharacterAsync(snapshot).ConfigureAwait(true);
        }).ConfigureAwait(true);
        // Persisted edits are no longer pending: a later save from another tab must
        // be able to change the same override without this tab writing it back.
        foreach (var row in CalculatorTrades) row.ClearDirty();
        await AppServices.RebindServerAsync(Account.Server).ConfigureAwait(true);
        AppServices.RefreshHotSet();
        AppServices.Sessions?.NotifyCharacterUpdated();
        StatusMessage = $"Saved {character.Name} ({Account.Server}).";
    }

    private async Task AddCharacterAsync()
    {
        var name = NewCharacterName.Trim();
        if (name.Length == 0) return;
        if (ProfileStateAccess.Read(() => Characters.Any(c =>
                string.Equals(c.Name, name, StringComparison.Ordinal))))
        {
            StatusMessage = $"Character '{name}' already exists.";
            return;
        }

        var character = new CharacterProfile { Name = name };
        await _store.SaveCharacterAsync(character).ConfigureAwait(true);
        ProfileStateAccess.Apply(() => Characters.Add(character));
        NewCharacterName = "";
        await SwitchAsync(name).ConfigureAwait(true);
    }

    private async Task ResolveIdentityAsync()
    {
        if (_activeCharacter is null || _identityResolver is null) return;
        var identity = await _identityResolver.ResolveAsync(_activeCharacter.Name).ConfigureAwait(true);
        if (identity is null)
        {
            StatusMessage = $"No gameinfo identity found for {_activeCharacter.Name}.";
            return;
        }

        await ProfileStateAccess.SerializeSaveAsync(async () =>
        {
            var snapshot = ProfileStateAccess.SnapshotAfter(_activeCharacter,
                () => _activeCharacter.PlayerId = identity.Id);
            await _store.SaveCharacterAsync(snapshot).ConfigureAwait(true);
        }).ConfigureAwait(true);
        StatusMessage = $"Resolved {identity.Name} as {identity.Id}.";
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
