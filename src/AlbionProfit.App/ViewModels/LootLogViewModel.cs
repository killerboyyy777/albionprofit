using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed record PlayerTotal(string Player, int Items, double Value);

public sealed class LootLogViewModel : INotifyPropertyChanged, IActivatable
{
    private bool _activated;
    private string _tierFilter = "";
    private string _status = "Loot events are deduplicated for 120 seconds.";

    public LootLogViewModel()
    {
        RefreshCommand = new RelayCommand(Refresh);
        ExportCommand = new RelayCommand(Export);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public void Activate()
    {
        if (_activated) return;
        _activated = true;
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ResettableCollection<LootEvent> Rows { get; } = [];

    public ObservableCollection<PlayerTotal> Players { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand RefreshCommand { get; }

    public ICommand ExportCommand { get; }

    public string TierFilter { get => _tierFilter; set { _tierFilter = value; OnPropertyChanged(); Refresh(); } }

    public string CsvPath { get; set; } = "loot-export.csv";

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    private void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        var prefix = string.IsNullOrWhiteSpace(TierFilter) ? null : TierFilter.Trim().ToUpperInvariant() + "_";
        var loots = await AppServices.Events.QueryLootsAsync(AppServices.Sessions.CurrentCharacter, null, prefix)
            .ConfigureAwait(true);
        UiDispatch.Invoke(() =>
        {
        Rows.ResetWith(loots);
        RowsView.Refresh();
        foreach (var loot in loots) Rows.Add(loot);
        RowsView.Refresh();

        Players.Clear();
        foreach (var player in loots.GroupBy(loot => loot.LooterName, StringComparer.Ordinal)
                     .Select(group => new PlayerTotal(group.Key, group.Count(), group.Sum(loot => loot.Value)))
                     .OrderByDescending(total => total.Value))
            Players.Add(player);
        Status = $"{loots.Count} loot events · {Players.Count} players";
        });
    }

    private void Export()
    {
        var prefix = string.IsNullOrWhiteSpace(TierFilter) ? null : TierFilter.Trim().ToUpperInvariant() + "_";
        var exported = AppServices.Events.ExportLootsCsvAsync(
            CsvPath, AppServices.Sessions.CurrentCharacter, null, prefix).GetAwaiter().GetResult();
        Status = $"Exported {exported} loot events to {CsvPath}";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
