using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class DashboardViewModel : INotifyPropertyChanged
{
    private string _filterModule = "All";
    private string _snapshotAge = "No baseline yet";
    private string _captureState = "Capture offline";
    private string _status = "Refresh to rank opportunities.";
    private bool _statusIsError;

    public DashboardViewModel()
    {
        Modules.Add("All");
        RefreshCommand = new RelayCommand(RefreshAsync);
        DismissFirstRunCommand = new RelayCommand(() =>
        {
            AppServices.FirstRun.Dismiss();
            OnPropertyChanged(nameof(FirstRunNote));
        });
        RowsView = CollectionViewSource.GetDefaultView(Rows);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Modules { get; } = [];

    public ObservableCollection<RankedOpportunity> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand RefreshCommand { get; }

    public ICommand DismissFirstRunCommand { get; }

    public string FirstRunNote => AppServices.FirstRun.IsFirstRun ? FirstRunService.Note : "";

    public string OfflineText => AppServices.IsOffline ? AppServices.OfflineMessage : "";

    public string FilterModule
    {
        get => _filterModule;
        set
        {
            if (!SetProperty(ref _filterModule, value)) return;
            ApplyModuleFilter();
            OnPropertyChanged(nameof(RowsView));
        }
    }

    /// <summary>Row cap used when the Optimizer's weights are unavailable or TopN is invalid.</summary>
    private const int DefaultRowLimit = 20;

    /// <summary>
    /// Match the Optimizer's own TopN so both tabs show the same number of rows.
    /// A missing weights object (or Optimizer) or a non-positive TopN falls back
    /// to the default instead of showing nothing or everything.
    /// </summary>
    private static int RowLimit()
    {
        var topN = AppServices.OptimizerViewModel?.Weights?.TopN ?? 0;
        return topN > 0 ? topN : DefaultRowLimit;
    }

    /// <summary>Rebuild the visible rows for the selected module without waiting for Refresh.</summary>
    private void ApplyModuleFilter()
    {
        // Use the Optimizer's own visibility rule so both tabs show the same rows.
        // Doability-blocked opportunities stay in AllRanked (they can be revealed
        // with Show hidden) but must not leak into the Dashboard's default lists.
        var ranked = AppServices.OptimizerViewModel.AllRanked.Where(OptimizerViewModel.IsVisibleRow);
        var shown = string.Equals(FilterModule, "All", StringComparison.Ordinal)
            ? ranked
            : ranked.Where(entry => string.Equals(entry.Opportunity.Module, FilterModule, StringComparison.Ordinal)).ToArray();
        Rows.Clear();
        foreach (var row in shown.Take(RowLimit())) Rows.Add(row);
        RowsView.Refresh();
    }

    public string SnapshotAge { get => _snapshotAge; set => SetProperty(ref _snapshotAge, value); }

    public string CaptureState { get => _captureState; set => SetProperty(ref _captureState, value); }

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

    public async Task RefreshAsync()
    {
        // Reuse the Optimizer's cached ranking when the character and weights are
        // unchanged; both tabs then read the same AllRanked instead of recalculating
        // twice. The Optimizer's explicit Recalculate button still forces a fresh pass.
        await AppServices.OptimizerViewModel.RecalculateAsync().ConfigureAwait(true);
        var ranked = AppServices.OptimizerViewModel.AllRanked;
        foreach (var module in ranked.Select(entry => entry.Opportunity.Module).Distinct(StringComparer.Ordinal))
            if (!Modules.Contains(module)) Modules.Add(module);

        ApplyModuleFilter();

        var last = await AppServices.Market.GetLastRefreshAsync(
            AppServices.Account.Server, "baseline").ConfigureAwait(true);
        SnapshotAge = last is null
            ? "No baseline yet"
            : FormatSnapshotAge((DateTimeOffset.UtcNow - last.Value).TotalMinutes);
        var capture = AppServices.Capture.PublishStatus();
        CaptureState = capture.GameDataDetected ? "Capture live" : capture.IsRunning ? "Capture listening" : "Capture offline";
        Status = $"{Rows.Count} best opportunities now";
    }

    // The UI is pinned to en-US, so the age figure uses invariant grouping (",")
    // like every other displayed number even when the thread culture is de-DE (".").
    internal static string FormatSnapshotAge(double minutes) =>
        $"Snapshot age: {minutes.ToString("N0", CultureInfo.InvariantCulture)} min";

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
