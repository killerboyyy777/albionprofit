using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using AlbionProfit.App.Common;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class AlertCenterViewModel : INotifyPropertyChanged
{
    private string _status = "In-app alerts only; no desktop notifications.";
    private bool _statusIsError;

    public AlertCenterViewModel()
    {
        RefreshCommand = new RelayCommand(Refresh);
        DismissCommand = new RelayCommand(() =>
        {
            if (Selected is not null) AppServices.Alerts.Dismiss(Selected.Id);
            Refresh();
        }, _ => Selected is not null);
        SnoozeCommand = new RelayCommand(() =>
        {
            if (Selected is not null) AppServices.Alerts.Snooze(Selected.Id, DateTimeOffset.UtcNow.AddMinutes(10));
            Refresh();
        }, _ => Selected is not null);
        JumpCommand = new RelayCommand(() =>
        {
            if (Selected is null) return;
            var city = Selected.Route.Split('→', '|', '-')[0].Trim();
            _ = AppServices.AddToWatchlistAsync(Selected.ItemId, city);
            if (Application.Current?.MainWindow?.DataContext is MainWindowViewModel main)
                main.SelectedModule = main.Modules.FirstOrDefault(module => module.Title == "Flipper");
        }, _ => Selected is not null);
        AppServices.Alerts.Changed += (_, _) => Refresh();
        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DealAlert> Rows { get; } = [];

    public ICommand RefreshCommand { get; }

    public ICommand DismissCommand { get; }

    public ICommand SnoozeCommand { get; }

    public ICommand JumpCommand { get; }

    public DealAlert? Selected { get; set; }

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

    private void Refresh()
    {
        var now = DateTimeOffset.UtcNow;
        var visible = AppServices.Alerts.Visible(now);
        UiDispatch.BeginInvoke(() =>
        {
            Rows.Clear();
            foreach (var alert in visible) Rows.Add(alert);
            Status = visible.Count == 0
                ? "No alerts right now"
                : $"{visible.Count} active alerts · route and snooze state shown per row";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Rows)));
        });
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
