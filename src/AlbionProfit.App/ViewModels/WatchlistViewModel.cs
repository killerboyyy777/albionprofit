using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class WatchlistViewModel : INotifyPropertyChanged
{
    private string _itemId = "";
    private string _city = "";
    private int _quality = 1;
    private long _maxBuy;
    private double _minMargin;
    private string _status = "Watchlist rules are per character.";

    public WatchlistViewModel()
    {
        AddCommand = new RelayCommand(AddAsync);
        RemoveCommand = new RelayCommand(RemoveAsync, _ => Selected is not null);
        AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(() => _ = RefreshAsync());
        _ = RefreshAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<WatchRule> Rules { get; } = [];

    public ICommand AddCommand { get; }

    public ICommand RemoveCommand { get; }

    public WatchRule? Selected { get; set; }

    public string ItemId { get => _itemId; set => SetProperty(ref _itemId, value); }

    public string City { get => _city; set => SetProperty(ref _city, value); }

    public int Quality { get => _quality; set => SetProperty(ref _quality, value); }

    public long MaxBuy { get => _maxBuy; set => SetProperty(ref _maxBuy, value); }

    public double MinMargin { get => _minMargin; set => SetProperty(ref _minMargin, value); }

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    private async Task RefreshAsync()
    {
        var character = AppServices.ActiveCharacter?.Name ?? "";
        var rules = await AppServices.Watchlist.ListRulesAsync(character).ConfigureAwait(true);
        UiDispatch.Invoke(() =>
        {
            Rules.Clear();
            foreach (var rule in rules) Rules.Add(rule);
            Status = $"{Rules.Count} rules for {character}";
        });
    }

    private async Task AddAsync()
    {
        if (string.IsNullOrWhiteSpace(ItemId)) return;
        await AppServices.Watchlist.AddRuleAsync(new WatchRule(
            AppServices.ActiveCharacter?.Name ?? "", ItemId.Trim(), Quality, City.Trim(), MaxBuy, MinMargin))
            .ConfigureAwait(true);
        await AppServices.RefreshWatchlistHotSetAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task RemoveAsync()
    {
        if (Selected is null) return;
        await AppServices.Watchlist.RemoveRuleAsync(Selected.Character, Selected.ItemId, Selected.Quality, Selected.City)
            .ConfigureAwait(true);
        await AppServices.RefreshWatchlistHotSetAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
