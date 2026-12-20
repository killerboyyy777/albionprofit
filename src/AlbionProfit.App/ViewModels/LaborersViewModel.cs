using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class LaborersViewModel : INotifyPropertyChanged
{
    private int _tier = 4;
    private string _city = "Bridgewatch";
    private double _resourcesPerDay = 500;
    private int _laborersPerHouse = 4;
    private int _houses = 2;
    private double _upkeep = 100;
    private string _status = "Ranked laborer profits using journal prices from the snapshot.";
    private bool _statusIsError;

    public LaborersViewModel()
    {
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
        foreach (var tier in new[] { 2, 3, 4, 5, 6, 7, 8 }) Tiers.Add(tier);
        CalculateCommand = new RelayCommand(Calculate);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        Calculate();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<int> Tiers { get; } = [];

    public ObservableCollection<string> Cities { get; } = [];

    public ObservableCollection<LaborerResult> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand CalculateCommand { get; }

    public int Tier { get => _tier; set => SetProperty(ref _tier, value); }

    public string City { get => _city; set => SetProperty(ref _city, value); }

    public double ResourcesPerDay { get => _resourcesPerDay; set => SetProperty(ref _resourcesPerDay, value); }

    public int LaborersPerHouse { get => _laborersPerHouse; set => SetProperty(ref _laborersPerHouse, value); }

    public int Houses { get => _houses; set => SetProperty(ref _houses, value); }

    public double Upkeep { get => _upkeep; set => SetProperty(ref _upkeep, value); }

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

    private void Calculate()
    {
        var results = AppServices.CraftCatalog.JournalBranchIds.Values
            .Select(branch => LaborerCalculator.Calculate(new LaborerInput(
                branch, Tier, ResourcesPerDay, LaborersPerHouse, Houses, Upkeep, City), AppServices.CraftCatalog))
            .OrderByDescending(result => result.TotalProfit)
            .ToArray();

        Rows.Clear();
        foreach (var result in results) Rows.Add(result);
        RowsView.Refresh();
        Status = $"{results.Length} laborer types · T{Tier} · {City}";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
