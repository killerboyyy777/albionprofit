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
    private bool _statusIsError;

    public LootLogViewModel()
    {
        RefreshCommand = new RelayCommand(Refresh);
        ExportCommand = new RelayCommand(Export, ex => SetStatusError("Export failed: " + ex.Message));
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

    private void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        var character = AppServices.Sessions.CurrentCharacter;
        var prefix = string.IsNullOrWhiteSpace(TierFilter) ? null : TierFilter.Trim().ToUpperInvariant() + "_";

        // Summary and per-player ranking are two SQL aggregates over the full filtered
        // set (identical predicates to the CSV export); the grid is capped at 500 rows.
        // This keeps the previous totals without reading or grouping every row in memory.
        var loots = await AppServices.Events.QueryLootsAsync(character, null, prefix)
            .ConfigureAwait(true);
        var totals = await AppServices.Events.GetLootTotalsAsync(character, prefix)
            .ConfigureAwait(true);
        var players = await AppServices.Events.QueryLootPlayerAggregatesAsync(character, prefix)
            .ConfigureAwait(true);
        UiDispatch.Invoke(() =>
        {
            Rows.ResetWith(loots);
            RowsView.Refresh();

            Players.Clear();
            foreach (var player in players)
                Players.Add(new PlayerTotal(player.Player, (int)player.Items, player.Value));
            Status = $"Loot events: {totals.Events} | Players: {totals.Players} | Period: All time";
        });
    }

    private void Export()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = CsvPath,
            DefaultExt = ".csv",
            AddExtension = true,
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        CsvPath = dialog.FileName;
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
