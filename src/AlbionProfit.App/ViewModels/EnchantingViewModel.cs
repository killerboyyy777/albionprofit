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

    public string Status { get => _status; set => SetProperty(ref _status, value); }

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

        var prices = await SnapshotPrices.LoadAsync(
            AppServices.Market, AppServices.Account.Server, ids.Distinct().ToArray()).ConfigureAwait(true);
        Result = EnchantCalculator.CalculateChain(ItemId, prices, AppServices.CraftCatalog,
            AppServices.Account.Premium, AppServices.Account.DefaultTaxRate);
        Status = Result.Steps.All(step => step.PricesKnown)
            ? $"{Result.Steps.Count} steps priced"
            : "Some prices are missing; affected steps show zero profit.";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
