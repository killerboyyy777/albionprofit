using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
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
        var profile = AppServices.ActiveCharacter;
        _plots = profile?.IslandSize ?? 1;
        _focusPool = profile?.FocusPool ?? 30_000;
        _farmingSpec = profile?.SpecLevels.GetValueOrDefault("island", 0) ?? 0;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Cities { get; } = [];

    public ObservableCollection<IslandResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand CalculateCommand { get; }

    public ICommand MarkTakenCommand { get; }

    public string City { get => _city; set => SetProperty(ref _city, value); }

    public bool Watered { get => _watered; set => SetProperty(ref _watered, value); }

    public int FarmingSpec { get => _farmingSpec; set => SetProperty(ref _farmingSpec, value); }

    public int Plots { get => _plots; set => SetProperty(ref _plots, value); }

    public int FocusPool { get => _focusPool; set => SetProperty(ref _focusPool, value); }

    public IslandResult? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value)) return;
            (MarkTakenCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    private async Task CalculateAsync()
    {
        var ids = IslandCatalog.Activities.SelectMany(activity => new[] { activity.Id, activity.OutputId })
            .Distinct(StringComparer.Ordinal).ToArray();
        var prices = await SnapshotPrices.LoadAsync(
            AppServices.Market, AppServices.Account.Server, ids, City).ConfigureAwait(true);

        var results = IslandCatalog.Activities
            .Select(activity => IslandCalculator.Calculate(new IslandInput(
                activity.Id, City, Watered, FarmingSpec, Plots, FocusPool, prices,
                IslandCity: City)))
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
        Status = $"{Rows.Count} activities · {City}" + (hidden > 0 ? $" · {hidden} hidden" : "");
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
