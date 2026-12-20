using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

public sealed class EnchantingViewModel : INotifyPropertyChanged
{
    private string _itemId = "";
    private EnchantChainResult? _result;
    private string _status = "Pick an item to price its enchant chain.";
    private bool _statusIsError;
    private bool _hasMissingPrices;
    private string _missingPriceText = "";

    public EnchantingViewModel()
    {
        var bases = AppServices.CraftCatalog.EnchantRequirements.Keys
            .Where(key => key.Contains('@', StringComparison.Ordinal))
            .Select(key => key.Split('@')[0])
            .Where(id => AppServices.Catalog.Items.ContainsKey(id))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal);
        foreach (var id in bases) Items.Add(id);
        ItemId = Items.FirstOrDefault() ?? "";
        CalculateCommand = new RelayCommand(CalculateAsync);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Items { get; } = [];

    public ICommand CalculateCommand { get; }

    public string ItemId { get => _itemId; set => SetProperty(ref _itemId, value); }

    public EnchantChainResult? Result { get => _result; set => SetProperty(ref _result, value); }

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

    /// <summary>True when the chain's base, resource or enchanted price was unavailable.</summary>
    public bool HasMissingPrices
    {
        get => _hasMissingPrices;
        private set => SetProperty(ref _hasMissingPrices, value);
    }

    /// <summary>Comma-separated ids of the prices that were unavailable.</summary>
    public string MissingPriceText
    {
        get => _missingPriceText;
        private set => SetProperty(ref _missingPriceText, value);
    }

    public void SetStatusError(string message)
    {
        Status = message;
        StatusIsError = true;
    }

    private async Task CalculateAsync()
    {
        if (string.IsNullOrWhiteSpace(ItemId)) return;
        var ids = new List<string> { ItemId };
        for (var level = 1; level <= 3; level++)
        {
            var key = $"{ItemId}@{level}";
            if (!AppServices.CraftCatalog.EnchantRequirements.TryGetValue(key, out var requirement)) break;
            ids.Add(key);
            ids.Add(requirement.ResourceId);
        }

        var neededIds = ids.Distinct(StringComparer.Ordinal).ToArray();
        var prices = await SnapshotPrices.LoadAsync(
            AppServices.Market, AppServices.Account.Server, neededIds).ConfigureAwait(true);

        var missing = neededIds.Where(id => !prices.TryGetValue(id, out var price) || price <= 0).ToArray();
        HasMissingPrices = missing.Length > 0;
        MissingPriceText = string.Join(", ", missing);

        Result = EnchantCalculator.CalculateChain(ItemId, prices, AppServices.CraftCatalog,
            AppServices.Premium, AppServices.Account.DefaultTaxRate);
        // With a price missing the calculator treats the resource as free, so TotalProfit
        // is fabricated. Show the missing ids in the error status instead of that profit.
        if (HasMissingPrices)
            SetStatusError($"{Result.Steps.Count} steps · profit hidden, missing prices: {MissingPriceText}");
        else
            Status = $"{Result.Steps.Count} steps priced";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
