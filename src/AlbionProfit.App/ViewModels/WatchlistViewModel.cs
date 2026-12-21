using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class WatchlistViewModel : INotifyPropertyChanged
{
    private string _itemId = "";
    private string _city = "Bridgewatch";
    private int _quality = 1;
    private string _maxBuy = "0";
    private string _minMargin = "0";
    private string _status = "Watchlist rules are per character.";
    private bool _statusIsError;

    public WatchlistViewModel()
    {
        AddCommand = new RelayCommand(AddAsync, ex => SetStatusError($"Could not add rule: {ex.Message}"));
        RemoveCommand = new RelayCommand(RemoveAsync, _ => Selected is not null);
        AppServices.Sessions.CharacterSwitched += (_, _) => UiDispatch.BeginInvoke(() => _ = RefreshAsync());
        _ = RefreshAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ResettableCollection<WatchRule> Rules { get; } = [];

    public IReadOnlyList<string> Cities => AodpOptions.DefaultLocations;

    public IReadOnlyList<int> Qualities => new[] { 1, 2, 3, 4, 5 };

    public ICommand AddCommand { get; }

    public ICommand RemoveCommand { get; }

    public WatchRule? Selected { get; set; }

    public string ItemId { get => _itemId; set => SetProperty(ref _itemId, value); }

    public string City { get => _city; set => SetProperty(ref _city, value); }

    public int Quality { get => _quality; set => SetProperty(ref _quality, value); }

    public string MaxBuy { get => _maxBuy; set => SetProperty(ref _maxBuy, value); }

    public string MinMargin { get => _minMargin; set => SetProperty(ref _minMargin, value); }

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

    /// <summary>Status wording for the rule count: "1 rule" / "N rules".</summary>
    internal static string RuleCount(int count) => count == 1 ? "1 rule" : $"{count} rules";

    private async Task RefreshAsync()
    {
        var character = AppServices.ActiveCharacter?.Name ?? "";
        var rules = await AppServices.Watchlist.ListRulesAsync(character).ConfigureAwait(true);
        UiDispatch.Invoke(() =>
        {
            Rules.ResetWith(rules);
            Status = Rules.Count == 0
                ? string.IsNullOrWhiteSpace(character) ? "No rules yet - select a character" : $"No rules for {character} yet"
                : $"{RuleCount(Rules.Count)} for {character}";
        });
    }

    private async Task AddAsync()
    {
        var item = ItemId?.Trim() ?? "";
        if (item.Length == 0)
        {
            SetStatusError("Enter an item id to add a rule.");
            return;
        }

        if (!TryParseMaxBuy(MaxBuy, out var maxBuy) || maxBuy < 0)
        {
            SetStatusError("Max buy must be a whole number.");
            return;
        }

        if (!TryParseMinMargin(MinMargin, out var minMargin) || minMargin < 0)
        {
            SetStatusError("Min margin % must be a number.");
            return;
        }

        var character = AppServices.ActiveCharacter?.Name ?? "";
        await AppServices.Watchlist.AddRuleAsync(new WatchRule(
            character, item, Quality, City?.Trim() ?? "", maxBuy, minMargin))
            .ConfigureAwait(true);
        await AppServices.RefreshWatchlistHotSetAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task RemoveAsync()
    {
        if (Selected is null) return;
        var answer = MessageBox.Show(
            $"Remove the rule for {Selected.ItemId} (quality {Selected.Quality}, {Selected.City})?",
            "Remove rule", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        await AppServices.Watchlist.RemoveRuleAsync(Selected.Character, Selected.ItemId, Selected.Quality, Selected.City)
            .ConfigureAwait(true);
        await AppServices.RefreshWatchlistHotSetAsync().ConfigureAwait(true);
        await RefreshAsync().ConfigureAwait(true);
    }

    internal static bool TryParseMaxBuy(string? text, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return true; // blank means no limit
        // Integer (not Number) has no AllowThousands, so "1,5" is rejected instead of becoming 15.
        // Prefer the user's culture (e.g. de-DE comma decimals), then fall back to invariant
        // so en-US input keeps working regardless of the ambient culture.
        var trimmed = text.Trim();
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.CurrentCulture, out value)
            || long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    internal static bool TryParseMinMargin(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return true; // blank means no limit
        // Float (not Number) has no AllowThousands, so a comma is not a grouping separator.
        // Try the current culture first so "12,5" means 12.5 in de-DE, then fall back to
        // invariant so "12.5" still parses when the ambient culture uses a comma decimal.
        var trimmed = text.Trim();
        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
