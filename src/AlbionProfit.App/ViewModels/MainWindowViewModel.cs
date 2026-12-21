using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class ModuleItem
{
    private Func<object>? _viewModelFactory;
    private Func<object, object>? _viewFactory;
    private object? _viewModel;
    private object? _view;

    /// <summary>Kept so callers that only need the metadata can use object initializers.</summary>
    public ModuleItem()
    {
    }

    public ModuleItem(string title, string glyph, string description,
        Func<object> viewModelFactory, Func<object, object> viewFactory)
    {
        Title = title;
        Glyph = glyph;
        Description = description;
        _viewModelFactory = viewModelFactory;
        _viewFactory = viewFactory;
    }

    public string Title { get; init; } = "";

    public string Glyph { get; init; } = "";

    public string Description { get; init; } = "";

    /// <summary>The single view-model instance for this module, created on first activation.</summary>
    public object ViewModel => _viewModel ??= _viewModelFactory?.Invoke() ?? new object();

    /// <summary>Bound by the shell's ContentControl; created once, on first activation only.</summary>
    public object View => _view ??= _viewFactory?.Invoke(ViewModel) ?? new object();

    public bool IsActivated => _viewModel is not null;

    /// <summary>
    /// Materializes the module exactly once and activates its view model (never its
    /// UserControl). Repeated selections reuse the same instances; the IActivatable
    /// implementations are themselves idempotent, so re-selection stays cheap.
    /// </summary>
    public void Activate()
    {
        _ = View;
        (ViewModel as IActivatable)?.Activate();
    }

    /// <summary>UIA fallbacks that inspect Header/DataContext still read the module title.</summary>
    public override string ToString() => Title;
}

public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private bool _isNavigationMenuOpen = true;
    private ModuleItem? _selectedModule;
    private string _serverStatusText = "Europe";
    private string _characterStatusText = "No character";
    private string _captureStatusText = "Capture offline";
    private string _locationStatusText = "Location unknown";
    private bool _isServerDetected = true;
    private CharacterProfile? _activeCharacter;
    private bool _syncingCharacter;
    private string _walletText = "0 silver";
    private bool _isCaptureActive;
    private Func<long>? _droppedCountSource;

    public MainWindowViewModel() : this(connectServices: true)
    {
    }

    /// <summary>
    /// Test seam for navigation/lazy-activation tests: skips the AppServices subscriptions
    /// so the shell can be exercised without initializing the service locator. Production
    /// always takes the parameterless constructor and wires the live services.
    /// </summary>
    internal MainWindowViewModel(bool connectServices)
    {
        ToggleNavigationCommand = new RelayCommand(() => IsNavigationMenuOpen = !IsNavigationMenuOpen);
        if (!connectServices) return;

        // Bind to the live collection so characters added at runtime appear in the header.
        Characters = AppServices.ProfileViewModel.Characters;
        _activeCharacter = AppServices.ProfileViewModel.ActiveCharacter;
        AppServices.Sessions.CharacterSwitched += Sessions_CharacterSwitched;
        AppServices.Capture.StatusChanged += Capture_StatusChanged;
        AppServices.Alerts.Changed += Alerts_Changed;
        RefreshWallet();
    }

    /// <summary>Header dots for capture/server/character state.</summary>
    public void ApplyCaptureStatus(CaptureStatusEvent status)
    {
        IsCaptureDetected = status.GameDataDetected;
        IsCaptureActive = status.IsRunning || AppServices.Sessions.IsCaptureActive;
        CaptureStatusText = status.IsRunning
            ? status.GameDataDetected ? "Capture live" : "Capture listening"
            : "Capture offline";
        // The dropped suffix is computed in the getter; raise even when the base wording
        // is unchanged so a new refusal count reaches the header on the next status event.
        OnPropertyChanged(nameof(CaptureStatusText));
        if (!string.IsNullOrWhiteSpace(status.Server)) ServerStatusText = status.Server;
        if (!string.IsNullOrWhiteSpace(status.Character)) CharacterStatusText = status.Character;
    }

    private void Capture_StatusChanged(object? sender, CaptureStatusEvent status) =>
        UiDispatch.Invoke(() => ApplyCaptureStatus(status));

    public int AlertCount => AppServices.Alerts.Visible(DateTimeOffset.UtcNow).Count;

    public ICommand ShowAlertsCommand { get; } = new RelayCommand(() =>
    {
        var window = Application.Current?.MainWindow;
        if (window?.DataContext is MainWindowViewModel viewModel)
        {
            var alertModule = viewModel.Modules.FirstOrDefault(module => module.Title == "Alerts");
            if (alertModule is not null) viewModel.SelectedModule = alertModule;
        }
    });

    /// <summary>Alt+M / Alt+X / Alt+C window chrome shortcuts.</summary>
    public ICommand MinimizeCommand { get; } = new RelayCommand(() =>
    {
        var window = Application.Current?.MainWindow;
        if (window is not null) window.WindowState = WindowState.Minimized;
    });

    public ICommand ToggleMaximizeCommand { get; } = new RelayCommand(() =>
    {
        var window = Application.Current?.MainWindow;
        if (window is null) return;
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    });

    public ICommand CloseCommand { get; } = new RelayCommand(() => Application.Current?.MainWindow?.Close());

    private void Alerts_Changed(object? sender, EventArgs e) => UiDispatch.Invoke(() => OnPropertyChanged(nameof(AlertCount)));

    public string WalletText
    {
        get => _walletText;
        private set => SetProperty(ref _walletText, value);
    }

    public void RefreshWallet() =>
        WalletText = $"{(AppServices.ActiveCharacter?.WalletSilver ?? 0).ToString("N0", CultureInfo.InvariantCulture)} silver";

    public ObservableCollection<CharacterProfile> Characters { get; } = [];

    public CharacterProfile? ActiveCharacter
    {
        get => _activeCharacter;
        set
        {
            if (_syncingCharacter || ReferenceEquals(_activeCharacter, value)) return;
            if (value is null)
            {
                _activeCharacter = null;
                OnPropertyChanged(nameof(ActiveCharacter));
                return;
            }
            // Do not publish the ComboBox selection before the tracker accepts it:
            // a refused manual switch (capture driving identity) would leave a stale
            // selection in the header.
            _ = ApplyManualCharacterSwitchAsync(value);
        }
    }

    private async Task ApplyManualCharacterSwitchAsync(CharacterProfile requested)
    {
        try
        {
            await AppServices.Sessions.ManualSwitchAsync(requested.Name).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            CaptureLog.WriteError(typeof(MainWindowViewModel), exception);
        }

        // The tracker is the source of truth. Only display a selection it actually
        // accepted; otherwise re-raise the binding so the ComboBox reverts.
        var accepted = string.Equals(AppServices.Sessions.CurrentCharacter, requested.Name,
            StringComparison.Ordinal);
        if (accepted)
        {
            if (!ReferenceEquals(_activeCharacter, requested))
            {
                _activeCharacter = requested;
                OnPropertyChanged(nameof(ActiveCharacter));
            }
        }
        else
        {
            OnPropertyChanged(nameof(ActiveCharacter));
        }
    }

    private void Sessions_CharacterSwitched(object? sender, CharacterChangedEventArgs e)
    {
        UiDispatch.Invoke(() => ApplyCharacterSwitch(e.CharacterName));
    }

    private void ApplyCharacterSwitch(string name)
    {
        _syncingCharacter = true;
        IsCaptureActive = AppServices.Capture.IsRunning || AppServices.Sessions.IsCaptureActive;
        _activeCharacter = Characters.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
                           ?? _activeCharacter; // unknown characters keep the previous selection
        OnPropertyChanged(nameof(ActiveCharacter));
        CharacterStatusText = name;
        IsCharacterDetected = true;
        RefreshWallet();
        _syncingCharacter = false;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsNavigationMenuOpen
    {
        get => _isNavigationMenuOpen;
        set
        {
            if (SetProperty(ref _isNavigationMenuOpen, value))
                OnPropertyChanged(nameof(NavigationMenuWidth));
        }
    }

    public double NavigationMenuWidth => _isNavigationMenuOpen ? 190 : 54;

    public ICommand ToggleNavigationCommand { get; }

    public ObservableCollection<ModuleItem> Modules { get; } = [];

    public ModuleItem? SelectedModule
    {
        get => _selectedModule;
        set
        {
            if (!SetProperty(ref _selectedModule, value)) return;
            // Activate the module's view model, not the UserControl (which never
            // implemented IActivatable, so heavy loads previously never started).
            value?.Activate();
        }
    }

    public string ServerStatusText
    {
        get => _serverStatusText;
        set
        {
            var display = string.IsNullOrWhiteSpace(value)
                ? value
                : char.ToUpperInvariant(value[0]) + value[1..];
            SetProperty(ref _serverStatusText, display);
        }
    }

    public string CharacterStatusText
    {
        get => _characterStatusText;
        set => SetProperty(ref _characterStatusText, value);
    }

    /// <summary>Bulk capture events refused by the live bus, surfaced in the header.</summary>
    public long DroppedCount => (_droppedCountSource ?? ReadLiveDroppedCount)();

    private static long ReadLiveDroppedCount() => AppServices.CaptureBus?.DroppedCount ?? 0;

    /// <summary>Test seam so status can be verified without initializing AppServices.</summary>
    internal void UseDroppedCountSource(Func<long> source) => _droppedCountSource = source;

    public string CaptureStatusText
    {
        get
        {
            var dropped = DroppedCount;
            return dropped > 0 ? $"{_captureStatusText} · {dropped} dropped" : _captureStatusText;
        }
        set => SetProperty(ref _captureStatusText, value);
    }

    public string LocationStatusText
    {
        get => _locationStatusText;
        set => SetProperty(ref _locationStatusText, value);
    }

    public bool IsServerDetected
    {
        get => _isServerDetected;
        set => SetProperty(ref _isServerDetected, value);
    }

    private bool _isCharacterDetected;
    private bool _isCaptureDetected;
    private bool _isLocationDetected;

    public bool IsCharacterDetected
    {
        get => _isCharacterDetected;
        set => SetProperty(ref _isCharacterDetected, value);
    }

    /// <summary>True while capture is driving identity; the manual selector is locked then.</summary>
    public bool IsCaptureActive
    {
        get => _isCaptureActive;
        private set
        {
            if (SetProperty(ref _isCaptureActive, value))
                OnPropertyChanged(nameof(CanSwitchCharacter));
        }
    }

    /// <summary>Header character selector is enabled only when a manual switch can succeed.</summary>
    public bool CanSwitchCharacter => !_isCaptureActive;

    public bool IsCaptureDetected
    {
        get => _isCaptureDetected;
        set => SetProperty(ref _isCaptureDetected, value);
    }

    public bool IsLocationDetected
    {
        get => _isLocationDetected;
        set => SetProperty(ref _isLocationDetected, value);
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
