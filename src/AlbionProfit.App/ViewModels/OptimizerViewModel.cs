using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class OptimizerViewModel : INotifyPropertyChanged
{
    private string _presetName = "Balanced";
    private string _status = "Recalculate to rank every module.";

    public OptimizerViewModel()
    {
        Weights = AppServices.OptimizerStore.LoadAsync(
            AppServices.Account.Server, AppServices.ActiveCharacter?.Name ?? "").GetAwaiter().GetResult();
        RecalculateCommand = new RelayCommand(RecalculateAsync);
        SaveCommand = new RelayCommand(SaveAsync);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public OptimizerWeights Weights { get; }

    public ObservableCollection<RankedOpportunity> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public IReadOnlyList<RankedOpportunity> AllRanked { get; private set; } = [];

    public ObservableCollection<string> Presets { get; } = [];

    public ICommand RecalculateCommand { get; }

    public ICommand SaveCommand { get; }

    public string PresetName { get => _presetName; set => SetProperty(ref _presetName, value); }

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    public async Task RecalculateAsync()
    {
        Status = "Collecting opportunities…";
        try
        {
            var opportunities = await AppServices.Collector.CollectAsync().ConfigureAwait(true);
            AllRanked = AppServices.Optimizer.Rank(opportunities, Weights, DateTimeOffset.UtcNow);
            Rows.Clear();
            foreach (var row in AllRanked) Rows.Add(row);
            RowsView.Refresh();
            Status = $"{opportunities.Count} opportunities · {Rows.Count} ranked";
        }
        catch (Exception exception)
        {
            Status = exception.Message;
        }
    }

    public async Task RefreshPresetsAsync()
    {
        var presets = await AppServices.OptimizerStore.ListPresetsAsync().ConfigureAwait(true);
        Presets.Clear();
        foreach (var preset in presets) Presets.Add(preset.Name);
    }

    public async Task LoadPresetAsync(string name)
    {
        var presets = await AppServices.OptimizerStore.ListPresetsAsync().ConfigureAwait(true);
        var preset = presets.FirstOrDefault(entry => entry.Name == name);
        if (preset is null) return;
        CopyWeights(preset.Weights, Weights);
        await RecalculateAsync().ConfigureAwait(true);
        Status = $"Loaded preset {name}";
    }

    private async Task SaveAsync()
    {
        await AppServices.OptimizerStore.SaveAsync(
            AppServices.Account.Server, AppServices.ActiveCharacter?.Name ?? "", Weights).ConfigureAwait(true);
        await AppServices.OptimizerStore.SavePresetAsync(PresetName, Weights).ConfigureAwait(true);
        await RefreshPresetsAsync().ConfigureAwait(true);
        await RecalculateAsync().ConfigureAwait(true);
        Status = $"Saved weights and preset {PresetName}";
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
