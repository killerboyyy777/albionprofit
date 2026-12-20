using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed record ResourceTotal(string Resource, long Quantity, double Value);

public sealed class GatheringViewModel : INotifyPropertyChanged, IActivatable
{
    private bool _activated;
    private bool _thisSession = true;
    private int? _tier;
    private string _status = "Gathered resources valued at cleaned AODP prices.";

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

    public ICommand RefreshCommand { get; }

    public bool ThisSession { get => _thisSession; set { _thisSession = value; OnPropertyChanged(); Refresh(); } }

    public int? Tier { get => _tier; set { _tier = value; OnPropertyChanged(); Refresh(); } }

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    private void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        var rows = await AppServices.History.QueryGatheringAsync(
            AppServices.Sessions.CurrentCharacter,
            ThisSession ? AppServices.Sessions.CurrentSessionId : null,
            Tier).ConfigureAwait(true);
        UiDispatch.Invoke(() =>
        {
        Rows.ResetWith(rows);
        foreach (var row in rows) Rows.Add(row);
        RowsView.Refresh();

        Resources.Clear();
        foreach (var total in rows.GroupBy(row => row.ResourceId, StringComparer.Ordinal)
                     .Select(group => new ResourceTotal(group.Key, group.Sum(row => row.Quantity),
                         group.Sum(row => row.Value)))
                     .OrderByDescending(total => total.Value))
            Resources.Add(total);
        Status = $"{Rows.Count} gathers · {rows.Sum(row => row.Quantity)} units · {rows.Sum(row => row.Value):N0} silver";
        });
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
