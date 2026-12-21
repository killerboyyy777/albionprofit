using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed record ResourceTotal(string Resource, long Quantity, double Value);

/// <summary>A selectable tier filter: the label is shown, the value feeds the query.</summary>
public sealed record TierOption(string Label, int? Value);

public sealed class GatheringViewModel : INotifyPropertyChanged, IActivatable
{
    private bool _activated;
    private bool _thisSession = true;
    private int? _tier;
    private string _status = "Gathered resources valued at cleaned AODP prices.";
    private bool _statusIsError;

    public GatheringViewModel()
    {
        RefreshCommand = new RelayCommand(Refresh);
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public void Activate()
    {
        if (_activated) return;
        _activated = true;
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ResettableCollection<GatheringRecord> Rows { get; } = [];

    public ObservableCollection<ResourceTotal> Resources { get; } = [];

    public ICollectionView RowsView { get; }

    /// <summary>"All" means no tier filter; only whole tiers T1-T8 are offered.</summary>
    public IReadOnlyList<TierOption> Tiers { get; } =
    [
        new TierOption("All", null),
        new TierOption("T1", 1),
        new TierOption("T2", 2),
        new TierOption("T3", 3),
        new TierOption("T4", 4),
        new TierOption("T5", 5),
        new TierOption("T6", 6),
        new TierOption("T7", 7),
        new TierOption("T8", 8)
    ];

    public ICommand RefreshCommand { get; }

    public bool ThisSession { get => _thisSession; set { _thisSession = value; OnPropertyChanged(); Refresh(); } }

    public int? Tier { get => _tier; set { _tier = value; OnPropertyChanged(); Refresh(); } }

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
        // The resource totals and "All time" status cover every row; only the grid
        // is limited to the store's page size, as with the CSV export.
        var rows = await AppServices.History.QueryGatheringAsync(
            AppServices.Sessions.CurrentCharacter,
            ThisSession ? AppServices.Sessions.CurrentSessionId : null,
            Tier,
            limit: 0).ConfigureAwait(true);
        UiDispatch.Invoke(() =>
        {
            Rows.ResetWith(rows.Take(HistoryStore.GridRowLimit));
            RowsView.Refresh();

            Resources.Clear();
            foreach (var total in rows.GroupBy(row => row.ResourceId, StringComparer.Ordinal)
                         .Select(group => new ResourceTotal(group.Key, group.Sum(row => row.Quantity),
                             group.Sum(row => row.Value)))
                         .OrderByDescending(total => total.Value))
                Resources.Add(total);
            var period = ThisSession ? "This session" : "All time";
            Status = FormatStatus(rows.Count, rows.Sum(row => row.Quantity),
                rows.Sum(row => row.Value), period);
        });
    }

    // The UI is pinned to en-US, so the silver figure uses invariant grouping (",")
    // like every other displayed number even when the thread culture is de-DE (".").
    internal static string FormatStatus(int gathers, long units, double silver, string period) =>
        $"Gathers: {gathers} | Units: {units} | Silver: {silver.ToString("N0", CultureInfo.InvariantCulture)} | Period: {period}";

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
