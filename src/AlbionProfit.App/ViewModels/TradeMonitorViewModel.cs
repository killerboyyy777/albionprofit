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
    // One gate across the grid read and all three aggregates so a refresh's rows and
    // figures always describe the same snapshot, even if refreshes overlap.
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);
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
        // Resolve both filters once so every query reads the same character/session.
        var character = MineOnly ? AppServices.Sessions.CurrentCharacter : null;
        var session = MineOnly ? AppServices.Sessions.CurrentSessionId : null;

        // Totals, item ranking and hourly buckets are three SQL aggregates over the
        // full filtered set (same predicates as before). Only the grid is capped at
        // 500 rows; nothing is grouped on the UI thread any more. All four reads share
        // one gate so the grid and its figures cannot describe different snapshots.
        var (trades, totals, ranking, hours) = await ReadTradeSnapshotAsync(character, session)
            .ConfigureAwait(true);

        UiDispatch.Invoke(() =>
        {
            Rows.ResetWith(trades);
            RowsView.Refresh();

            Ranking.Clear();
            foreach (var row in ranking)
                Ranking.Add(new ItemRanking(row.ItemId, row.Quantity, row.NetSilver));

            ByHour.Clear();
            foreach (var bucket in hours)
                ByHour.Add(new HourBucket(bucket.Hour, bucket.NetSilver, (int)bucket.Trades));

            var period = MineOnly ? "This session" : "All time";
            Status = $"Trades: {totals.Trades} | Items: {totals.Items} | Period: {period}";
        });
    }

    private async Task<(IReadOnlyList<TradeEvent> Trades, TradeTotals Totals,
        IReadOnlyList<TradeItemAggregate> Ranking, IReadOnlyList<TradeHourAggregate> Hours)>
        ReadTradeSnapshotAsync(string? character, string? session)
    {
        await _snapshotGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var trades = await AppServices.Events.QueryTradesAsync(character, session)
                .ConfigureAwait(false);
            var totals = await AppServices.Events.GetTradeTotalsAsync(character, session)
                .ConfigureAwait(false);
            var ranking = await AppServices.Events.QueryTradeItemAggregatesAsync(character, session)
                .ConfigureAwait(false);
            var hours = await AppServices.Events.QueryTradeHourAggregatesAsync(character, session)
                .ConfigureAwait(false);
            return (trades, totals, ranking, hours);
        }
        finally
        {
            _snapshotGate.Release();
        }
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

    /// <summary>Oracle for the SQL ranking: lets tests compare the aggregate against
    /// the same full-set calculation the view used before the SQL split.</summary>
    internal static double ExpectedNetSilver(TradeEvent trade) => SignedNetSilver(trade);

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
