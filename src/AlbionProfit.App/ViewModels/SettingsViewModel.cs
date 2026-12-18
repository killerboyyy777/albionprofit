using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Common;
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

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
