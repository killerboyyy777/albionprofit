using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using AlbionProfit.App.Calc;
using AlbionProfit.App.Common;
using AlbionProfit.App.Data;
using AlbionProfit.App.Profile;
using AlbionProfit.App.Services;

namespace AlbionProfit.App.ViewModels;

/// <summary>How the enchanted item is sold: fill a bid or post an ask (setup fee).</summary>
public sealed record EnchantGestureOption(string Display, MarketChannel Value);

public sealed class EnchantingViewModel : INotifyPropertyChanged
{
    private string _itemId = "";
    private MarketChannel _sellChannel = MarketChannel.Instant;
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
        ExitStrategies =
        [
            new EnchantGestureOption("Fill buy order", MarketChannel.Instant),
            new EnchantGestureOption("Post sell order (+setup fee)", MarketChannel.Order)
        ];
        // Per-character/per-calculator channel preference, with instant fill as default.
        var profile = AppServices.ActiveCharacter;
        if (profile is not null)
            _sellChannel = TradePreferences.Channels(profile, AppServices.Account, "Enchanting").Sell;
        CalculateCommand = new RelayCommand(CalculateAsync);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<string> Items { get; } = [];

    public IReadOnlyList<EnchantGestureOption> ExitStrategies { get; }

    public ICommand CalculateCommand { get; }

    public string ItemId { get => _itemId; set => SetProperty(ref _itemId, value); }

    /// <summary>Posting a sell order charges the 2.5% setup fee on after-tax proceeds.</summary>
    public MarketChannel SellChannel
    {
        get => _sellChannel;
        set => SetProperty(ref _sellChannel, value);
    }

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
        var profile = AppServices.ActiveCharacter ?? new CharacterProfile();
        var account = AppServices.Account;
        var cities = TradePreferences.Cities(profile, "Enchanting");
        var channels = TradePreferences.Channels(profile, account, "Enchanting");
        var options = new EnchantTradeOptions(channels.Buy, SellChannel);
        // Base and resource costs come from the source city; enchanted exits from the target.
        var prices = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in await SnapshotPrices.LoadAsync(
                     AppServices.Market, account.Server, neededIds, cities.Buy).ConfigureAwait(true))
            prices[entry.Key] = entry.Value;
        var exits = await SnapshotPrices.LoadAsync(
            AppServices.Market, account.Server, neededIds, cities.Sell).ConfigureAwait(true);
        foreach (var key in neededIds.Where(key => key.Contains('@', StringComparison.Ordinal)))
            if (exits.TryGetValue(key, out var exitPrice)) prices[key] = exitPrice;

        var missing = neededIds.Where(id => !prices.TryGetValue(id, out var price) || price <= 0).ToArray();
        HasMissingPrices = missing.Length > 0;
        MissingPriceText = string.Join(", ", missing);

        Result = EnchantCalculator.CalculateChain(ItemId, prices, AppServices.CraftCatalog,
            AppServices.Premium, account.DefaultTaxRate, options);
        // With a price missing the calculator treats the resource as free, so TotalProfit
        // is fabricated. Show the missing ids in the error status instead of that profit.
        if (HasMissingPrices || !Result.AllPricesKnown)
        {
            var absent = string.Join(", ", missing.Concat(!prices.TryGetValue(ItemId, out var basePrice) || basePrice <= 0
                ? new[] { ItemId } : Array.Empty<string>()).Distinct(StringComparer.Ordinal));
            SetStatusError($"{Result.Steps.Count} steps · profit hidden, missing prices: {absent}");
        }
        else
            Status = $"{Result.Steps.Count} steps priced · {cities.Buy} → {cities.Sell}"
                     + (SellChannel == MarketChannel.Order ? " · posted sell (setup fee)" : "")
                     + await PriceAgeText(neededIds, account.Server).ConfigureAwait(true);
    }

    /// <summary>Reports whether the chain used a captured live quote or a cached snapshot.</summary>
    private static async Task<string> PriceAgeText(IReadOnlyList<string> ids, string server)
    {
        try
        {
            var quotes = await AppServices.Market.GetQuotesAsync(server, ids, AodpOptions.DefaultLocations, [1])
                .ConfigureAwait(true);
            var now = AppServices.Clock?.UtcNow ?? DateTimeOffset.UtcNow;
            var maxAge = AppServices.FlipFilters.MaxPriceAge;
            var picked = ids.Select(id => quotes.Where(quote => string.Equals(quote.ItemId, id, StringComparison.Ordinal))
                    .Select(quote =>
                    {
                        var live = quote.Source == QuoteSource.Live
                            ? new FreshPrice(quote.SellPriceMin, quote.SellPriceMinAt, "live")
                            : new FreshPrice(0, null, "live");
                        var snapshot = new FreshPrice(quote.SellPriceMin, quote.SellPriceMinAt, "snapshot");
                        return PriceFreshness.Pick(now, maxAge, live, snapshot);
                    }).FirstOrDefault())
                .Where(price => price is not null && !price.IsMissing)
                .Select(price => price!).ToArray();
            if (picked.Length == 0) return "";
            var live = picked.Count(price => string.Equals(price.Source, "live", StringComparison.Ordinal));
            var ages = picked.Where(price => price.AsOf is not null)
                .Select(price => now - price.AsOf!.Value).ToArray();
            var source = live == picked.Length ? "live" : live > 0 ? $"{live} live / snapshot" : "snapshot";
            return ages.Length == 0
                ? $" · prices {source}"
                : $" · prices {source}, oldest {ages.Max().TotalMinutes:0} min";
        }
        catch (Exception)
        {
            return ""; // a status line must never fail the calculation
        }
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
