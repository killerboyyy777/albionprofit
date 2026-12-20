using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class StorageHistoryViewModel : INotifyPropertyChanged, IActivatable
{
    private bool _activated;
    private string _container = "";
    private string _city = "";
    private string _item = "";
    private string _status = "Storage deltas from the capture, with running balance.";

    public StorageHistoryViewModel()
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

    public ResettableCollection<StorageChange> Rows { get; } = [];

    public ICollectionView RowsView { get; }

    public ICommand RefreshCommand { get; }

    public ICommand ExportCommand { get; }

    public string Container { get => _container; set { _container = value; OnPropertyChanged(); Refresh(); } }

    public string City { get => _city; set { _city = value; OnPropertyChanged(); Refresh(); } }

    public string Item { get => _item; set { _item = value; OnPropertyChanged(); Refresh(); } }

    public string CsvPath { get; set; } = "storage-export.csv";

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    private void Refresh() => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        var rows = await AppServices.History.QueryStorageAsync(
            AppServices.Sessions.CurrentCharacter,
            string.IsNullOrWhiteSpace(Container) ? null : Container.Trim(),
            string.IsNullOrWhiteSpace(City) ? null : City.Trim(),
            string.IsNullOrWhiteSpace(Item) ? null : Item.Trim()).ConfigureAwait(true);
        UiDispatch.Invoke(() =>
        {
            Rows.ResetWith(rows);
            RowsView.Refresh();
            Status = $"{Rows.Count} changes · balance {Rows.FirstOrDefault()?.Balance ?? 0}";
        });
    }

    private void Export()
    {
        var exported = AppServices.History.ExportStorageCsvAsync(CsvPath,
            AppServices.Sessions.CurrentCharacter,
            string.IsNullOrWhiteSpace(Container) ? null : Container.Trim(),
            string.IsNullOrWhiteSpace(City) ? null : City.Trim(),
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
