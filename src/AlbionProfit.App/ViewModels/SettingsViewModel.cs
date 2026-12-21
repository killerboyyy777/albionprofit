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
    private string _status = "Live capture is optional. AlbionProfit works with market data from the official Albion API; start capture for live in-game updates.";
    private bool _statusIsError;

    public SettingsViewModel()
    {
        StartCommand = new RelayCommand(Start);
        StopCommand = new RelayCommand(Stop);
        SaveAlertsCommand = new RelayCommand(SaveAlertsAsync);
        SaveCaptureCommand = new RelayCommand(SaveCaptureAsync);
        AppServices.AlertSettingsChanged += (_, _) => OnPropertyChanged(nameof(Alerts));
        Status = AppServices.LastCaptureMessage;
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

    /// <summary>Backend availability without requesting elevation.</summary>
    public string BackendStatus => NpcapDetector.Describe()
        + " If the game itself runs elevated, capture needs elevation too.";

    public ICommand StartCommand { get; }

    public ICommand StopCommand { get; }

    public ICommand SaveAlertsCommand { get; }

    public ICommand SaveCaptureCommand { get; }

    public AlertSettings Alerts => AppServices.AlertSettings;

    /// <summary>Informational version comes from Directory.Build.props, the same value the MSI uses.</summary>
    public string Version => Assembly.GetExecutingAssembly()
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.1.0";

    private async Task SaveAlertsAsync()
    {
        try
        {
            await AppServices.SaveAlertSettingsAsync(Alerts).ConfigureAwait(true);
            Status = "Alert thresholds and module toggles saved.";
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not save alert settings: {exception.Message}");
        }
    }

    private async Task SaveCaptureAsync()
    {
        try
        {
            await AppServices.SaveCaptureSettingsAsync(AppServices.CaptureSettings).ConfigureAwait(true);
            Status = "Capture settings saved.";
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not save capture settings: {exception.Message}");
        }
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
            SaveLifecycle();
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
            SaveLifecycle();
        }
    }

    public bool StartAtLogin
    {
        get => AppServices.Lifecycle.StartAtLogin;
        set
        {
            AppServices.Lifecycle.StartAtLogin = value;
            OnPropertyChanged();
            SaveLifecycle();
        }
    }

    public bool IsCloseEnabled => StartWithGame;

    private void SaveLifecycle() => _ = SaveLifecycleSafeAsync();

    private async Task SaveLifecycleSafeAsync()
    {
        try
        {
            await AppServices.SaveLifecycleSettingsAsync(AppServices.Lifecycle).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not save lifecycle settings: {exception.Message}");
        }
    }

    /// <summary>Capture-at-launch; ON by default and persisted per install.</summary>
    public bool StartCapture
    {
        get => AppServices.CaptureSettings.StartCapture;
        set
        {
            if (AppServices.CaptureSettings.StartCapture == value) return;
            AppServices.CaptureSettings.StartCapture = value;
            OnPropertyChanged();
            _ = SaveCaptureSafeAsync();
        }
    }

    /// <summary>
    /// Share captured market orders with the Albion Online Data Project; ON by
    /// default and persisted per install. Takes effect on the next publish.
    /// </summary>
    public bool UploadToAodp
    {
        get => AppServices.CaptureSettings.UploadToAodp;
        set
        {
            if (AppServices.CaptureSettings.UploadToAodp == value) return;
            AppServices.CaptureSettings.UploadToAodp = value;
            OnPropertyChanged();
            _ = SaveCaptureSafeAsync();
        }
    }

    private async Task SaveCaptureSafeAsync()
    {
        try
        {
            await AppServices.SaveCaptureSettingsAsync(AppServices.CaptureSettings).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not save capture setting: {exception.Message}");
        }
    }

    public int RetentionDays
    {
        get => AppServices.RetentionSettings.Days;
        set
        {
            if (value < 1 || AppServices.RetentionSettings.Days == value) return;
            AppServices.RetentionSettings.Days = value;
            OnPropertyChanged();
            _ = SaveRetentionSafeAsync();
        }
    }

    public bool KeepForever
    {
        get => AppServices.RetentionSettings.KeepForever;
        set
        {
            if (AppServices.RetentionSettings.KeepForever == value) return;
            AppServices.RetentionSettings.KeepForever = value;
            OnPropertyChanged();
            _ = SaveRetentionSafeAsync();
        }
    }

    private async Task SaveRetentionSafeAsync()
    {
        try
        {
            await AppServices.SaveRetentionSettingsAsync(AppServices.RetentionSettings).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not save retention settings: {exception.Message}");
        }
    }

    private void Start()
    {
        AppServices.Capture.SelectedProvider = Provider;
        AppServices.ManualStartCapture();
        Status = AppServices.LastCaptureMessage;
    }

    private void Stop()
    {
        AppServices.ManualStopCapture();
        Status = AppServices.LastCaptureMessage;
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
