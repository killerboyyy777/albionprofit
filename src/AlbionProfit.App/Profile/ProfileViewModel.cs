using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Input;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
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

public sealed class ProfileViewModel : INotifyPropertyChanged
{
    private readonly ProfileStore _store;
    private readonly IGameinfoIdentityResolver? _identityResolver;
    private CharacterProfile? _activeCharacter;
    private string _newCharacterName = "";
    private string _statusMessage = "";

    public ProfileViewModel(
        ProfileStore store,
        ProfileState state,
        IGameinfoIdentityResolver? identityResolver = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _identityResolver = identityResolver;
        Account = state.Account;

        // Share the store's list so runtime-added characters are visible everywhere.
        Characters = state.Characters;
        SetActiveCharacter(state.Active, persist: false);

        SaveCommand = new RelayCommand(SaveAsync);
        AddCharacterCommand = new RelayCommand(AddCharacterAsync);
        ResolveIdentityCommand = new RelayCommand(ResolveIdentityAsync,
            _ => ActiveCharacter is not null && _identityResolver is not null);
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

    public ICommand SaveCommand { get; }

    public ICommand AddCharacterCommand { get; }

    public ICommand ResolveIdentityCommand { get; }

    private void SetActiveCharacter(CharacterProfile? character, bool persist)
    {
        if (ReferenceEquals(_activeCharacter, character)) return;
        _activeCharacter = character;
        UiDispatch.Invoke(() =>
        {
            OnPropertyChanged(nameof(ActiveCharacter));
            OnPropertyChanged(nameof(MaterialsJson)); // repopulate the editor for the new character
            RefreshCategories();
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
        if (_activeCharacter is null) return;
        // Apply every edit under the shared profile gate, then persist a detached copy.
        // Both run under the save gate so a capture snapshot taken earlier cannot
        // overwrite these TierCaps/Spec edits with a stale whole-row upsert.
        await ProfileStateAccess.SerializeSaveAsync(async () =>
        {
            var snapshot = ProfileStateAccess.SnapshotAfter(_activeCharacter, () =>
            {
                foreach (var setting in Categories)
                {
                    _activeCharacter.TierCaps[setting.Category] = setting.TierCap;
                    _activeCharacter.EnchantCaps[setting.Category] = setting.EnchantCap;
                    // Zero means "not learned"; writing it as a real level would make the
                    // hot set treat every category as unlearned and skip every item.
                    if (setting.SpecLevel > 0)
                        _activeCharacter.SpecLevels[setting.Category] = setting.SpecLevel;
                    else
                        _activeCharacter.SpecLevels.Remove(setting.Category);
                    _activeCharacter.LaborerCounts[setting.Category] = setting.LaborerCount;
                }
            });

            await _store.SaveAccountAsync(Account).ConfigureAwait(true);
            await _store.SaveCharacterAsync(snapshot).ConfigureAwait(true);
        }).ConfigureAwait(true);
        await AppServices.RebindServerAsync(Account.Server).ConfigureAwait(true);
        AppServices.RefreshHotSet();
        AppServices.Sessions?.NotifyCharacterUpdated();
        StatusMessage = $"Saved {_activeCharacter.Name} ({Account.Server}).";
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
