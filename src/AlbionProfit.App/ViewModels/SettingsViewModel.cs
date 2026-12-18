using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    private CaptureProviderKind _provider = CaptureProviderKind.Npcap;
    private string _status = "Capture backends require the ported packet library and a running game.";

    public SettingsViewModel()
    {
        StartCommand = new RelayCommand(Start);
        StopCommand = new RelayCommand(Stop);
        SaveAlertsCommand = new RelayCommand(SaveAlerts);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Array Providers => Enum.GetValues<CaptureProviderKind>();

    public CaptureProviderKind Provider
    {
        get => _provider;
        set => SetProperty(ref _provider, value);
    }

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    public ICommand StartCommand { get; }

    public ICommand StopCommand { get; }

    public ICommand SaveAlertsCommand { get; }

    public AlertSettings Alerts => AppServices.AlertSettings;

    public string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.1.0";

    private async void SaveAlerts()
    {
        await AppServices.SaveAlertSettingsAsync(Alerts).ConfigureAwait(true);
        Status = "Alert thresholds and module toggles saved.";
    }

    public bool StartWithGame
    {
        get => AppServices.Lifecycle.StartWithGame;
        set
        {
            AppServices.Lifecycle.StartWithGame = value;
            if (!value) AppServices.Lifecycle.CloseWithGame = false;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseWithGame));
            OnPropertyChanged(nameof(IsCloseEnabled));
            _ = SaveLifecycleAsync();
        }
    }

    public bool CloseWithGame
    {
        get => AppServices.Lifecycle.CloseWithGame;
        set
        {
            if (!StartWithGame) return;
            AppServices.Lifecycle.CloseWithGame = value;
            OnPropertyChanged();
            _ = SaveLifecycleAsync();
        }
    }

    public bool StartAtLogin
    {
        get => AppServices.Lifecycle.StartAtLogin;
        set
        {
            AppServices.Lifecycle.StartAtLogin = value;
            OnPropertyChanged();
            _ = SaveLifecycleAsync();
        }
    }

    public bool IsCloseEnabled => StartWithGame;

    private static async Task SaveLifecycleAsync() =>
        await AppServices.SaveLifecycleSettingsAsync(AppServices.Lifecycle).ConfigureAwait(true);

    private void Start()
    {
        AppServices.Capture.SelectedProvider = Provider;
        var result = AppServices.Capture.Start();
        Status = result.Success ? result.Message : $"Capture failed: {result.Message}";
    }

    private void Stop()
    {
        AppServices.Capture.Stop();
        Status = "Capture stopped.";
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }
}
