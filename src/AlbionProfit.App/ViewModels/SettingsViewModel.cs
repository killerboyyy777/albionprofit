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
    private readonly Func<(long Failed, long Dropped)> _uploadCounts;
    private readonly Func<string?> _backendDiagnostic;
    private readonly System.Windows.Threading.DispatcherTimer? _uploadTimer;

    public SettingsViewModel()
        : this(() => (AppServices.AodpUploader?.FailedCount ?? 0,
                      AppServices.AodpUploader?.DroppedCount ?? 0), startTimer: true)
    {
    }

    /// <summary>
    /// Headless seam: tests inject the uploader counts instead of depending on the
    /// process-wide service locator. The public constructor above reads the live
    /// <see cref="AppServices.AodpUploader"/> on every access.
    /// </summary>
    internal SettingsViewModel(Func<(long Failed, long Dropped)> uploadCounts,
        bool startTimer = false, Func<string?>? backendDiagnostic = null)
    {
        _uploadCounts = uploadCounts ?? throw new ArgumentNullException(nameof(uploadCounts));
        _backendDiagnostic = backendDiagnostic ?? DescribeLiveBackendDiagnostic;
        StartCommand = new RelayCommand(Start);
        StopCommand = new RelayCommand(Stop);
        SaveAlertsCommand = new RelayCommand(SaveAlertsAsync);
        SaveCaptureCommand = new RelayCommand(SaveCaptureAsync);
        BackupCommand = new RelayCommand(BackupAsync);
        RestoreCommand = new RelayCommand(RestoreAsync);
        AppServices.AlertSettingsChanged += (_, _) => OnPropertyChanged(nameof(Alerts));
        Status = AppServices.LastCaptureMessage;

        // Refresh the live status line on a timer; a test-built VM has no dispatcher,
        // so it simply reads the counts on access through UploadStatus.
        if (startTimer && System.Windows.Application.Current is not null)
        {
            _uploadTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            _uploadTimer.Tick += (_, _) => RefreshUploadStatus();
            _uploadTimer.Start();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Both packet sources are offered; Sockets is shown as not implemented yet.</summary>
    public CaptureProviderKind[] Providers => [CaptureProviderKind.Npcap, CaptureProviderKind.Sockets];

    public CaptureProviderKind Provider
    {
        get => _provider;
        set
        {
            if (!SetProperty(ref _provider, value)) return;
            OnPropertyChanged(nameof(BackendStatus));
        }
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

    /// <summary>Backend availability and the specific reason capture is unavailable, without requesting elevation.</summary>
    public string BackendStatus => DescribeBackendStatus(
        NpcapDetector.Describe(), Provider, _backendDiagnostic(),
        AppServices.Capture?.IsRunning ?? false, AppServices.Capture?.GameDataDetected ?? false);

    /// <summary>Specific capture state/failure shown beside the packet source controls.</summary>
    public string CaptureStatus => _backendDiagnostic() ?? AppServices.LastCaptureMessage;

    /// <summary>
    /// Composes the honest backend status: Npcap setup state, Sockets availability,
    /// the backend's specific failure (game not running, Npcap missing/denied,
    /// elevated game, no Albion traffic), and the elevation caveat.
    /// </summary>
    internal static string DescribeBackendStatus(string npcapDescription, CaptureProviderKind provider,
        string? diagnostic, bool isRunning = false, bool gameDataDetected = false)
    {
        var parts = new List<string> { npcapDescription };
        if (provider == CaptureProviderKind.Sockets)
            parts.Add("Raw-socket capture is not implemented yet; choose Npcap.");
        if (!string.IsNullOrWhiteSpace(diagnostic))
            parts.Add(diagnostic);
        else if (isRunning && !gameDataDetected)
            parts.Add("Capture is active but no Albion Online traffic has been seen yet.");
        parts.Add("If the game itself runs elevated, capture needs elevation too.");
        return string.Join(" ", parts);
    }

    private static string? DescribeLiveBackendDiagnostic()
    {
        var capture = AppServices.Capture;
        if (capture is null) return null;
        var parts = new List<string>();
        if (capture.LastFailure is { Length: > 0 } failure) parts.Add(failure);
        var autoStatus = AppServices.LastCaptureMessage;
        if (IsFailureText(autoStatus) && !parts.Contains(autoStatus, StringComparer.Ordinal))
            parts.Add(autoStatus);
        if (capture.IsRunning && !capture.GameDataDetected
            && !parts.Any(part => part.Contains("no Albion traffic", StringComparison.OrdinalIgnoreCase)))
            parts.Add("Capture is active but no Albion Online traffic has been seen yet; check that the game is running and connected.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private static bool IsFailureText(string message) =>
        message.Contains("unavailable", StringComparison.OrdinalIgnoreCase)
        || message.Contains("not implemented", StringComparison.OrdinalIgnoreCase)
        || message.Contains("failed", StringComparison.OrdinalIgnoreCase);

    public ICommand StartCommand { get; }

    public ICommand StopCommand { get; }

    public ICommand SaveAlertsCommand { get; }

    public ICommand SaveCaptureCommand { get; }

    public ICommand BackupCommand { get; }

    public ICommand RestoreCommand { get; }

    /// <summary>
    /// Last AODP upload counters. FailedCount/DroppedCount used to be readable only by
    /// tests; surfacing them here makes a failing or saturated upload visible in Settings.
    /// Market prices and orders are the only data the uploader ever touches.
    /// </summary>
    public string UploadStatus
    {
        get
        {
            var (failed, dropped) = _uploadCounts();
            return FormatUploadStatus(failed, dropped);
        }
    }

    internal static string FormatUploadStatus(long failed, long dropped) =>
        $"AODP upload: {failed} failed batches, {dropped} dropped orders.";

    /// <summary>Raises a change notification so a bound UploadStatus text refreshes.</summary>
    public void RefreshUploadStatus() => OnPropertyChanged(nameof(UploadStatus));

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

    private async Task BackupAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Back up AlbionProfit data",
            FileName = $"albionprofit-backup-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            DefaultExt = BackupService.BackupExtension,
            AddExtension = true,
            Filter = BackupService.BackupFilter
        };
        if (dialog.ShowDialog() != true) return;
        var path = dialog.FileName;
        try
        {
            var archived = await Task.Run(() => BackupService.Backup(path, AppServices.StoreDirectory))
                .ConfigureAwait(true);
            Status = $"Backed up {archived} files to {path}";
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not back up data: {exception.Message}");
        }
    }

    private async Task RestoreAsync()
    {
        var file = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose an AlbionProfit backup",
            CheckFileExists = true,
            DefaultExt = BackupService.BackupExtension,
            Filter = BackupService.BackupFilter
        };
        if (file.ShowDialog() != true) return;

        var folder = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Choose a folder for the restored data (not the live store folder or its parent)"
        };
        if (folder.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        var target = folder.SelectedPath;
        if (BackupService.IsLiveStoreTarget(target))
        {
            SetStatusError("Choose a folder that is not the app's live store folder (or a parent of it).");
            return;
        }
        try
        {
            var restored = await Task.Run(() => BackupService.Restore(file.FileName, target))
                .ConfigureAwait(true);
            Status = $"Restored {restored} files to {target}. Copy them into the app's store folder before the next launch.";
        }
        catch (Exception exception)
        {
            SetStatusError($"Could not restore backup: {exception.Message}");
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
        var message = AppServices.LastCaptureMessage;
        if (!AppServices.Capture.IsRunning && IsFailureText(message)) SetStatusError(message);
        else Status = message;
        OnPropertyChanged(nameof(BackendStatus));
        OnPropertyChanged(nameof(CaptureStatus));
    }

    private void Stop()
    {
        AppServices.ManualStopCapture();
        Status = AppServices.LastCaptureMessage;
        OnPropertyChanged(nameof(BackendStatus));
        OnPropertyChanged(nameof(CaptureStatus));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
