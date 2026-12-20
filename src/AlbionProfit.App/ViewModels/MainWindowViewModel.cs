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
    public string Title { get; init; } = "";

    public string Glyph { get; init; } = "";

    public string Description { get; init; } = "";

    public object View { get; init; } = new();

    /// <summary>UIA fallbacks that inspect Header/DataContext still read the module title.</summary>
    public override string ToString() => Title;
}

public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private bool _isNavigationMenuOpen = true;
    private ModuleItem? _selectedModule;
    private string _serverStatusText = "europe";
    private string _characterStatusText = "No character";
    private string _captureStatusText = "Capture offline";
    private string _locationStatusText = "Location unknown";
    private bool _isServerDetected = true;
    private CharacterProfile? _activeCharacter;
    private bool _syncingCharacter;
    private string _walletText = "0 silver";

    public MainWindowViewModel()
    {
        ToggleNavigationCommand = new RelayCommand(() => IsNavigationMenuOpen = !IsNavigationMenuOpen);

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
        CaptureStatusText = status.IsRunning
            ? status.GameDataDetected ? "Capture live" : "Capture listening"
            : "Capture offline";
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

    public ObservableCollection<CharacterProfile> Characters { get; }

    public CharacterProfile? ActiveCharacter
    {
        get => _activeCharacter;
        set
        {
            if (_syncingCharacter || ReferenceEquals(_activeCharacter, value)) return;
            _activeCharacter = value;
            OnPropertyChanged(nameof(ActiveCharacter));
            if (value is not null) _ = AppServices.Sessions.ManualSwitchAsync(value.Name);
        }
    }

    private void Sessions_CharacterSwitched(object? sender, CharacterChangedEventArgs e)
    {
        UiDispatch.Invoke(() => ApplyCharacterSwitch(e.CharacterName));
    }

    private void ApplyCharacterSwitch(string name)
    {
        _syncingCharacter = true;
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
            (value?.View as IActivatable)?.Activate();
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

    public string CaptureStatusText
    {
        get => _captureStatusText;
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
