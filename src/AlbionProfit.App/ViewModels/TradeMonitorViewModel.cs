using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed record ItemRanking(string ItemId, long Quantity, double NetSilver);

public sealed record HourBucket(int Hour, double NetSilver, int Trades);

public sealed class TradeMonitorViewModel : INotifyPropertyChanged, IActivatable
{
    private bool _mineOnly = true;
    private bool _activated;
    private string _status = "Captured sales, purchases and mails.";
    private bool _statusIsError;

    public TradeMonitorViewModel()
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

    public ResettableCollection<TradeEvent> Rows { get; } = [];

    public ObservableCollection<ItemRanking> Ranking { get; } = [];

    public ObservableCollection<HourBucket> ByHour { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand RefreshCommand { get; }

    public bool MineOnly { get => _mineOnly; set { _mineOnly = value; OnPropertyChanged(); Refresh(); } }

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
        // Aggregate over the full filtered set, matching the CSV export; only the
        // grid is capped at the store's paging limit.
        var trades = await AppServices.Events.QueryTradesAsync(
            MineOnly ? AppServices.Sessions.CurrentCharacter : null,
            MineOnly ? AppServices.Sessions.CurrentSessionId : null,
            limit: 0).ConfigureAwait(true);

        UiDispatch.Invoke(() =>
        {
            Rows.ResetWith(trades.Take(EventStore.GridRowLimit));
            RowsView.Refresh();

            Ranking.Clear();
            foreach (var group in trades.GroupBy(trade => trade.ItemId, StringComparer.Ordinal)
                         .Select(group => new ItemRanking(group.Key, group.Sum(trade => trade.Quantity),
                             group.Sum(SignedNetSilver)))
                         .OrderByDescending(row => row.NetSilver))
                Ranking.Add(group);

            ByHour.Clear();
            foreach (var bucket in trades.GroupBy(trade => trade.Timestamp.Hour)
                         .Select(group => new HourBucket(group.Key,
                             group.Sum(SignedNetSilver), group.Count()))
                         .OrderBy(row => row.Hour))
                ByHour.Add(bucket);

            var period = MineOnly ? "This session" : "All time";
            Status = $"Trades: {trades.Count} | Items: {Ranking.Count} | Period: {period}";
        });
    }

    /// <summary>
    /// Signed silver impact of a trade: a purchase spends silver (negative), a sale
    /// earns it. Mails ("mail") and any other unknown direction keep their recorded
    /// amount as-is rather than being silently flipped.
    /// </summary>
    private static double SignedNetSilver(TradeEvent trade)
    {
        var net = (double)trade.PricePerUnit * trade.Quantity - trade.Tax;
        return trade.Kind switch
        {
            "purchase" => -net,
            "sale" or "mail" => net,
            _ => net
        };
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
