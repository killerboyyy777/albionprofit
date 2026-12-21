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
    private string _city = "Bridgewatch";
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

    public ObservableCollection<IslandResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand CalculateCommand { get; }

    public ICommand MarkTakenCommand { get; }

    public string City { get => _city; set => SetProperty(ref _city, value); }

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
        var ids = IslandCatalog.Activities.SelectMany(activity => new[] { activity.Id, activity.OutputId })
            .Distinct(StringComparer.Ordinal).ToArray();
        var prices = await SnapshotPrices.LoadAsync(
            AppServices.Market, AppServices.Account.Server, ids, City).ConfigureAwait(true);

        var missing = ids.Where(id => !prices.TryGetValue(id, out var price) || price <= 0).ToArray();
        HasMissingPrices = missing.Length > 0;
        MissingPriceText = string.Join(", ", missing);

        var results = IslandCatalog.Activities
            .Select(activity => IslandCalculator.Calculate(new IslandInput(
                activity.Id, City, Watered, FarmingSpec, Plots, FocusPool, prices,
                IslandCity: City, Premium: AppServices.Premium)))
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

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
