using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class OptimizerViewModel : INotifyPropertyChanged, IActivatable
{
    private bool _activated;
    private bool _weightsLoaded;
    private int _generation;
    // Signature of the inputs that produced AllRanked. A matching signature means a
    // previous pass already ranked the same character with the same weights, so the
    // next RecalculateAsync can reuse it instead of collecting and scoring again.
    private string? _rankedSignature;
    private string _presetName = "Balanced";
    private string _status = "Recalculate to rank every module.";
    private bool _statusIsError;
    private bool _showHidden;
    private bool _showActual;

    public OptimizerViewModel()
    {
        Weights = new OptimizerWeights();
        AppServices.Sessions.CharacterSwitched += (_, _) =>
        {
            // The Dashboard ranks through RecalculateAsync even before activation,
            // so invalidation must happen regardless of whether the tab was shown.
            _weightsLoaded = false;
            Interlocked.Increment(ref _generation);
            if (!_activated) return;
            UiDispatch.BeginInvoke(() =>
            {
                _ = ReloadWeightsAsync();
                _ = RecalculateAsync();
            });
        };
        // The explicit Recalculate button always re-collects; the shared/automatic
        // paths (Dashboard refresh, tab activation, filter toggle) reuse when unchanged.
        RecalculateCommand = new RelayCommand(() => RecalculateAsync(force: true));
        SaveCommand = new RelayCommand(SaveAsync);
        ToggleHiddenCommand = new RelayCommand(() => { ShowHidden = !ShowHidden; _ = RecalculateAsync(); });
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public void Activate()
    {
        if (_activated) return;
        _activated = true;
        // Two posted passes instead of one: pass 1 reloads weights and presets,
        // then posts pass 2 for the comparatively expensive collect/rank work.
        // The tab can paint between the turns, so first paint is no longer gated
        // by the whole deferred block. Both passes are generation-guarded, so a
        // character switch during either one supersedes it safely.
        UiDispatch.BeginInvoke(() => _ = InitializeAsync());
    }

    private async Task InitializeAsync()
    {
        var generation = _generation;
        await ReloadWeightsAsync().ConfigureAwait(true);
        if (!IsCurrent(generation, _generation, _weightsLoaded)) return;
        await RefreshPresetsAsync().ConfigureAwait(true);
        if (generation != _generation) return;
        // Post pass 2 as its own dispatcher turn so the tab paints before collect/rank.
        UiDispatch.BeginInvoke(() => _ = RankAfterActivationAsync(generation));
    }

    private async Task RankAfterActivationAsync(int generation)
    {
        if (!IsCurrent(generation, _generation, _weightsLoaded)) return;
        await RecalculateAsync().ConfigureAwait(true);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public OptimizerWeights Weights { get; }

    public ResettableCollection<RankedOpportunity> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public IReadOnlyList<RankedOpportunity> AllRanked { get; private set; } = [];

    public ObservableCollection<string> Presets { get; } = [];

    public ICommand RecalculateCommand { get; }

    public ICommand SaveCommand { get; }

    public ICommand ToggleHiddenCommand { get; }

    public bool ShowHidden
    {
        get => _showHidden;
        set
        {
            if (!SetProperty(ref _showHidden, value)) return;
            ApplyRowFilter();
            // The grid binds RowsView directly, so let the binding know the view changed.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowsView)));
        }
    }

    /// <summary>Show the real-trade profit next to the estimate when a basis exists.</summary>
    public bool ShowActual
    {
        get => _showActual;
        set
        {
            if (!SetProperty(ref _showActual, value)) return;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowsView)));
        }
    }

    /// <summary>Display formatting is invariant, never the ambient culture's separators.</summary>
    internal static string FormatSilver(double value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>Estimated profit with the actual figure beside it when available.</summary>
    public string ProfitDisplay(Opportunity opportunity) =>
        opportunity.ActualProfit is { } actual && ShowActual
            ? $"{FormatSilver(opportunity.ExpectedProfit)} / {FormatSilver(actual)} ({opportunity.ProfitBasis})"
            : FormatSilver(opportunity.ExpectedProfit);

    /// <summary>Rebuild the visible rows from the last ranked set using the current hidden-row switch.</summary>
    private void ApplyRowFilter()
    {
        Rows.ResetWith(AllRanked.Where(entry => ShowHidden || IsVisibleRow(entry)));
        RowsView.Refresh();
    }

    private bool _loadingPreset;
    private string? _pendingPreset;
    private bool _suppressPresetSelection;

    public string PresetName
    {
        get => _presetName;
        set
        {
            // Repopulating Presets briefly clears the TwoWay SelectedItem binding;
            // ignore that transient null/auto-selection instead of loading a preset.
            if (_suppressPresetSelection) return;
            if (!SetProperty(ref _presetName, value) || string.IsNullOrWhiteSpace(value)) return;
            _pendingPreset = value;
            // A selection made during a load is queued and applied when it finishes.
            if (_loadingPreset) return;
            _ = LoadPresetAsync(value);
        }
    }

    /// <summary>A load started under one generation is stale after a character switch.</summary>
    internal static bool IsCurrent(int capturedGeneration, int currentGeneration, bool weightsLoaded) =>
        capturedGeneration == currentGeneration && weightsLoaded;

    /// <summary>
    /// Default row visibility shared with the Dashboard: a doability-blocked row
    /// stays out of the visible lists until the user opts into Show hidden.
    /// </summary>
    internal static bool IsVisibleRow(RankedOpportunity entry) => entry.DoabilityReason.Length == 0;

    private void SetPresetNameSilently(string name)
    {
        // Always raise, even when the value is unchanged: Presets.Clear() pushes null
        // through the TwoWay SelectedItem binding, so the ComboBox can stay unselected
        // while PresetName still holds the restored name. Re-raising reselects it.
        // PresetName is itself the selected-preset property, so no second notification
        // is needed here.
        _presetName = name;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PresetName)));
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

    /// <summary>
    /// Identity of the ranked result. Besides the character (generation) and the
    /// scoring weights, ranking depends on the active profile's tier/enchant caps
    /// (they filter items before scoring), the doability switches (they decide each
    /// row's DoabilityReason) and the market data revision (prices feed every score).
    /// An unchanged signature means the previous AllRanked is still valid and can be
    /// shared with the Dashboard / reused on activation.
    /// </summary>
    internal static string RankingSignature(
        int generation, OptimizerWeights weights,
        string profileCaps = "", string doabilityFilters = "", string marketRevision = "") =>
        string.Create(CultureInfo.InvariantCulture,
            $"{generation}|{weights.SilverPerHour}|{weights.Roi}|{weights.AbsoluteProfit}|" +
            $"{weights.Risk}|{weights.Effort}|{weights.TopN}|" +
            $"{profileCaps}|{doabilityFilters}|{marketRevision}");

    /// <summary>Stable, order-independent key over the per-category caps that filter items.</summary>
    internal static string ProfileCapsKey(CharacterProfile profile) => ProfileStateAccess.Read(() =>
        string.Join(";", CharacterProfile.Categories.Select(category =>
            string.Create(CultureInfo.InvariantCulture,
                $"{category}:{profile.TierCaps.GetValueOrDefault(category, 8)}/" +
                $"{profile.EnchantCaps.GetValueOrDefault(category, 3)}"))));

    /// <summary>Key over the switches that decide a ranked row's DoabilityReason.</summary>
    internal static string DoabilityFiltersKey(DoabilityFilters filters) =>
        string.Concat(new[]
        {
            filters.Master, filters.Affordability, filters.CraftMastery, filters.RefineMastery,
            filters.MaterialsVsMoney, filters.CarryWeight, filters.IslandSize, filters.LaborerSlots
        }.Select(flag => flag ? '1' : '0'));

    /// <summary>
    /// The market data this pass priced against. A snapshot refresh changes the
    /// baseline/hotset timestamps and must invalidate an otherwise unchanged ranking.
    /// </summary>
    private static async Task<string> MarketRevisionAsync()
    {
        var market = AppServices.Market;
        if (market is null) return "";
        try
        {
            var server = AppServices.Account.Server;
            var baseline = await market.GetLastRefreshAsync(server, "baseline").ConfigureAwait(true);
            var hotSet = await market.GetLastRefreshAsync(server, "hotset").ConfigureAwait(true);
            return string.Create(CultureInfo.InvariantCulture, $"{baseline:O}|{hotSet:O}");
        }
        catch (Exception)
        {
            // A failed market read must not block ranking; the next pass retries.
            return "";
        }
    }

    /// <summary>
    /// Ranks opportunities once and shares the result with the Dashboard. Pass
    /// <paramref name="force"/> for an explicit recalculate/refresh so it re-collects
    /// even when nothing changed; the automatic paths reuse the cached ranking.
    /// </summary>
    public async Task RecalculateAsync(bool force = false)
    {
        // The Dashboard reaches ranking before the Optimizer tab is shown; make sure
        // the saved per-character weights are loaded in that path too. Capture the
        // generation BEFORE that await: a switch during the reload must abort this pass.
        var generation = _generation;
        if (!_weightsLoaded) await ReloadWeightsAsync().ConfigureAwait(true);
        if (!IsCurrent(generation, _generation, _weightsLoaded)) return;

        var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
        var caps = ProfileCapsKey(profile);
        var filters = DoabilityFiltersKey(profile.Filters);
        var marketRevision = await MarketRevisionAsync().ConfigureAwait(true);
        // The market read awaited above; a switch during it supersedes this pass.
        if (generation != _generation) return;

        var signature = RankingSignature(generation, Weights, caps, filters, marketRevision);
        if (!force && string.Equals(_rankedSignature, signature, StringComparison.Ordinal))
        {
            // Same character and weights as the last successful pass: reuse AllRanked
            // rather than collecting and scoring a second time.
            ApplyRowFilter();
            return;
        }

        Status = "Collecting opportunities…";
        try
        {
            var opportunities = await AppServices.Collector.CollectAsync().ConfigureAwait(true);
            if (generation != _generation) return; // a newer character switch superseded this pass
            AllRanked = AppServices.Optimizer.Rank(opportunities, Weights, DateTimeOffset.UtcNow)
                .Select(entry =>
                {
                    var verdict = AppServices.Doability.Evaluate(entry.Opportunity, profile, profile.Filters);
                    return entry with { DoabilityReason = string.Join(", ", verdict.Reasons) };
                })
                .ToArray();
            _rankedSignature = signature;
            var hidden = AllRanked.Count(entry => entry.DoabilityReason.Length > 0);
            var actual = opportunities.Count(entry => entry.ActualProfit is not null);
            ApplyRowFilter();
            Status = $"{opportunities.Count} opportunities · {Rows.Count} ranked"
                     + (hidden > 0 ? $" · {hidden} hidden by filter (Show hidden to undo)" : "")
                     + (actual > 0 ? $" · {actual} with actual profit" : "");
        }
        catch (Exception exception)
        {
            // A failed pass must not be cached as a valid ranking.
            _rankedSignature = null;
            SetStatusError(exception.Message);
        }
    }

    public async Task RefreshPresetsAsync()
    {
        // Presets are global: the store keys them by name alone (name is the PK),
        // while weights are per account/character. Reuse a name across characters.
        var presets = await AppServices.OptimizerStore.ListPresetsAsync().ConfigureAwait(true);
        var selected = PresetName;
        _suppressPresetSelection = true;
        try
        {
            Presets.Clear();
            foreach (var preset in presets) Presets.Add(preset.Name);
        }
        finally
        {
            _suppressPresetSelection = false;
        }
        // Clear() pushes null through the TwoWay SelectedItem into PresetName; restore
        // the selected name silently after repopulating so Save does not need a retype.
        SetPresetNameSilently(selected);
    }

    public async Task LoadPresetAsync(string name)
    {
        if (_loadingPreset) return;
        _loadingPreset = true;
        try
        {
            var presets = await AppServices.OptimizerStore.ListPresetsAsync().ConfigureAwait(true);
            var preset = presets.FirstOrDefault(entry => entry.Name == name);
            if (preset is null) return;
            CopyWeights(preset.Weights, Weights);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Weights)));
            await RecalculateAsync(force: true).ConfigureAwait(true);
            Status = $"Loaded preset {name}";
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not load preset {name}: {exception.Message}");
        }
        finally
        {
            _loadingPreset = false;
            var pending = _pendingPreset;
            if (!string.IsNullOrWhiteSpace(pending) && !string.Equals(pending, name, StringComparison.Ordinal))
                _ = LoadPresetAsync(pending);
        }
    }

    private async Task ReloadWeightsAsync()
    {
        var generation = _generation;
        var character = AppServices.ActiveCharacter?.Name ?? "";
        var weights = await AppServices.OptimizerStore.LoadAsync(AppServices.Account.Server, character)
            .ConfigureAwait(true);
        // An older load finishing after a character switch must not overwrite the
        // newly selected character's weights.
        if (generation != _generation
            || !string.Equals(character, AppServices.ActiveCharacter?.Name ?? "", StringComparison.Ordinal))
            return;
        CopyWeights(weights, Weights);
        _weightsLoaded = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Weights)));
    }

    private async Task SaveAsync()
    {
        if (_loadingPreset)
        {
            SetStatusError("Wait for the preset to finish loading before saving.");
            return;
        }
        // Presets.Clear() in RefreshPresetsAsync pushes null through the TwoWay
        // SelectedItem binding, so capture and restore the name around the refresh.
        var name = PresetName;
        if (string.IsNullOrWhiteSpace(name))
        {
            SetStatusError("Enter a preset name before saving.");
            return;
        }
        await AppServices.OptimizerStore.SaveAsync(
            AppServices.Account.Server, AppServices.ActiveCharacter?.Name ?? "", Weights).ConfigureAwait(true);
        await AppServices.OptimizerStore.SavePresetAsync(name, Weights).ConfigureAwait(true);
        await RefreshPresetsAsync().ConfigureAwait(true);
        SetPresetNameSilently(name);
        await RecalculateAsync(force: true).ConfigureAwait(true);
        Status = $"Saved weights and preset {name}";
    }

    internal static void CopyWeights(OptimizerWeights from, OptimizerWeights to)
    {
        to.SilverPerHour = from.SilverPerHour;
        to.Roi = from.Roi;
        to.AbsoluteProfit = from.AbsoluteProfit;
        to.Risk = from.Risk;
        to.Effort = from.Effort;
        to.TopN = from.TopN;
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
