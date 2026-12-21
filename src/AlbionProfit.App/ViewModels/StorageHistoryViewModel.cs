using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class StorageHistoryViewModel : INotifyPropertyChanged, IActivatable
{
    private const string AllCities = "All";
    private readonly DispatcherTimer _queryTimer;
    // Held across the grid read and the summary so both describe one snapshot.
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);

    private bool _activated;
    private int _refreshGeneration;
    private string _container = "";
    private string _city = AllCities;
    private string _item = "";
    private string _status = "Storage deltas from the capture, with running balance.";
    private bool _statusIsError;

    public StorageHistoryViewModel()
    {
        RefreshCommand = new RelayCommand(RefreshNow);
        ExportCommand = new RelayCommand(Export, ex => SetStatusError("Export failed: " + ex.Message));
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        Cities.Add(AllCities);
        foreach (var city in AodpOptions.DefaultLocations) Cities.Add(city);
        _queryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _queryTimer.Tick += (_, _) => { _queryTimer.Stop(); RefreshNow(); };
    }

    public void Activate()
    {
        if (_activated) return;
        _activated = true;
        RefreshNow();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ResettableCollection<StorageChange> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    /// <summary>"All" plus the eight configured Europe cities; bound to the city filter.</summary>
    public ObservableCollection<string> Cities { get; } = [];

    public ICommand RefreshCommand { get; }

    public ICommand ExportCommand { get; }

    public string Container { get => _container; set { _container = value; OnPropertyChanged(); ScheduleRefresh(); } }

    public string City { get => _city; set { _city = value; OnPropertyChanged(); ScheduleRefresh(); } }

    public string Item { get => _item; set { _item = value; OnPropertyChanged(); ScheduleRefresh(); } }

    public string CsvPath { get; set; } = "storage-export.csv";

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

    /// <summary>"All" is the no-city sentinel; the query logic still receives null for it.</summary>
    private string? CityFilter =>
        string.IsNullOrWhiteSpace(City) || string.Equals(City, AllCities, StringComparison.OrdinalIgnoreCase)
            ? null
            : City.Trim();

    private void RefreshNow() => _ = RefreshAsync();

    private void ScheduleRefresh()
    {
        _queryTimer.Stop();
        _queryTimer.Start();
    }

    private async Task RefreshAsync()
    {
        var generation = Interlocked.Increment(ref _refreshGeneration);
        // Resolve every filter once; the grid and the aggregate use identical values.
        var character = AppServices.Sessions.CurrentCharacter;
        var container = string.IsNullOrWhiteSpace(Container) ? null : Container.Trim();
        var city = CityFilter;
        var item = string.IsNullOrWhiteSpace(Item) ? null : Item.Trim();

        // One SQL aggregate covers the whole filtered set (same predicates as the CSV
        // export); the grid reads only the newest 500 rows. No in-memory grouping and
        // no unlimited row materialisation on the UI thread. Both reads share one gate
        // so the visible rows and their totals cannot describe different snapshots.
        var (rows, totals) = await ReadStorageSnapshotAsync(character, container, city, item)
            .ConfigureAwait(true);
        // Before: one Rows.ResetWith(rows) on first activation blocked 300–440 ms in a
        // single dispatcher turn. After: clear once and fill in 100-row batches,
        // yielding between them. A filter change during the fill supersedes this pass.
        if (generation != Volatile.Read(ref _refreshGeneration)) return;
        await GridRowChunker.ApplyAsync(
                Rows, rows, GridRowChunker.YieldToDispatcherAsync,
                () => generation == Volatile.Read(ref _refreshGeneration))
            .ConfigureAwait(true);
        if (generation != Volatile.Read(ref _refreshGeneration)) return;
        RowsView.Refresh();
        Status = $"Changes: {totals.Changes} | Balance: {FormatBalance(totals.LatestBalance)} | Period: All time";
    }

    /// <summary>Display formatting is invariant, never the ambient culture's separators.</summary>
    internal static string FormatBalance(long balance) => balance.ToString("N0", CultureInfo.InvariantCulture);

    private async Task<(IReadOnlyList<StorageChange> Rows, StorageTotals Totals)>
        ReadStorageSnapshotAsync(string? character, string? container, string? city, string? item)
    {
        await _snapshotGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var rows = await AppServices.History.QueryStorageAsync(character, container, city, item)
                .ConfigureAwait(false);
            var totals = await AppServices.History.GetStorageTotalsAsync(character, container, city, item)
                .ConfigureAwait(false);
            return (rows, totals);
        }
        finally
        {
            _snapshotGate.Release();
        }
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
        var exported = AppServices.History.ExportStorageCsvAsync(CsvPath,
            AppServices.Sessions.CurrentCharacter,
            string.IsNullOrWhiteSpace(Container) ? null : Container.Trim(),
            CityFilter,
            string.IsNullOrWhiteSpace(Item) ? null : Item.Trim()).GetAwaiter().GetResult();
        Status = $"Exported {exported} changes to {CsvPath}";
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
