using System.Globalization;
using AlbionProfit.App.Capture.PhotonPackageParser;
using AlbionProfit.App.Profile;

namespace AlbionProfit.App.Capture;

/// <summary>
/// Decodes the packet shapes we need today: character detection and market orders.
/// The real market-order operation code and parameter layout still need in-game
/// verification; the synthetic layout below is exercised by the unit tests.
/// </summary>
public sealed class MarketOrderEventDecoder
{
    public byte? OperationCode { get; set; }

    public bool TryDecode(byte operationCode, IReadOnlyDictionary<byte, object> parameters,
        DateTimeOffset timestamp, string character, out MarketOrderEvent domainEvent)
    {
        domainEvent = null!;
        if (!OperationCode.HasValue || operationCode != OperationCode.Value) return false;
        return TryDecode(parameters, timestamp, character, out domainEvent);
    }

    public bool TryDecode(IReadOnlyDictionary<byte, object> parameters, DateTimeOffset timestamp,
        string character, out MarketOrderEvent domainEvent)
    {
        domainEvent = null!;
        if (!TryText(parameters, 0, out var itemId)
            || !TryText(parameters, 1, out var city)
            || !TryNumber(parameters, 2, out var quality)
            || !TryNumber(parameters, 3, out var sellPrice)
            || !TryNumber(parameters, 4, out var sellAmount)
            || !TryNumber(parameters, 5, out var buyPrice)
            || !TryNumber(parameters, 6, out var buyAmount))
            return false;

        // A malformed packet must never publish a fresh live quote: quality is 1..5
        // and negative prices/amounts are noise, not orders.
        if (quality < 1 || quality > 5
            || sellPrice < 0 || sellAmount < 0 || buyPrice < 0 || buyAmount < 0)
            return false;

        domainEvent = new MarketOrderEvent(itemId, city, (int)quality, (long)sellPrice, (long)sellAmount,
            (long)buyPrice, (long)buyAmount, timestamp, character);
        return true;
    }

    private static bool TryText(IReadOnlyDictionary<byte, object> parameters, byte key, out string value)
    {
        value = "";
        if (!parameters.TryGetValue(key, out var raw)) return false;
        value = raw as string ?? (raw as byte[] is { } bytes ? Encoding.UTF8.GetString(bytes) : "");
        return value.Length > 0;
    }

    private static bool TryNumber(IReadOnlyDictionary<byte, object> parameters, byte key, out long value)
    {
        value = 0;
        return parameters.TryGetValue(key, out var raw)
               && raw is not null
               && long.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
                   NumberStyles.Any, CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>Photon parser that publishes domain events for character and market changes.</summary>
public sealed class CaptureReceiver : PhotonParser, ICharacterChangeSource
{
    public const byte NewCharacterEventCode = 29;
    private const int MaxTrackedMailTypes = 512;

    private readonly IEventBus _bus;
    private readonly MarketOrderEventDecoder _orders = new();
    private readonly Func<string> _activeCharacter;
    private readonly Func<string> _server;
    private readonly Dictionary<string, string> _mailTypes = new(StringComparer.Ordinal);

    public CaptureReceiver(
        IEventBus bus,
        Func<string>? activeCharacter = null,
        Func<string>? server = null)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _activeCharacter = activeCharacter ?? (() => "");
        _server = server ?? (() => "europe");
    }

    public MarketOrderEventDecoder Orders => _orders;

    /// <summary>Set from recorded packets during in-game validation; disabled by default.</summary>
    public byte? MailReadOperationCode { get; set; }

    public byte? MailInfosOperationCode { get; set; }

    public byte? LootEventCode { get; set; }

    public event EventHandler<CharacterChangedEventArgs>? CharacterChanged;

    protected override void OnRequest(byte operationCode, Dictionary<byte, object> parameters)
    {
    }

    protected override void OnResponse(byte operationCode, short returnCode, string debugMessage,
        Dictionary<byte, object> parameters)
    {
        var now = DateTimeOffset.UtcNow;
        if (_orders.TryDecode(operationCode, parameters, now, _activeCharacter(), out var order))
            _ = _bus.PublishAsync(order);

        if (MailInfosOperationCode.HasValue && operationCode == MailInfosOperationCode.Value)
        {
            // The mail-infos response carries the type of each mail; remember the newest
            // ones so a later mail body can be stamped as a purchase or a sale instead of
            // "mail". Each response replaces the previous snapshot and is capped, so the
            // cache cannot grow for the lifetime of a long-running capture process.
            _mailTypes.Clear();
            var infos = TradeEventParser.ParseMailInfos(parameters);
            foreach (var info in infos.Skip(Math.Max(0, infos.Count - MaxTrackedMailTypes)))
                _mailTypes[info.MailId.ToString(CultureInfo.InvariantCulture)] = info.Type;
        }

        if (MailReadOperationCode.HasValue && operationCode == MailReadOperationCode.Value
            && parameters.TryGetValue(1, out var body) && body is not null)
        {
            var mailId = parameters.TryGetValue(0, out var id) ? ValueText.Decode(id) : "";
            var mailType = _mailTypes.GetValueOrDefault(mailId);
            var trade = TradeEventParser.ParseMailBody(ValueText.Decode(body), _activeCharacter(), "", now,
                mailId, TradeEventParser.MailKind(mailType));
            if (trade is not null) _ = _bus.PublishAsync(trade);
        }

    }

    protected override void OnEvent(byte code, Dictionary<byte, object> parameters)
    {
        if (LootEventCode.HasValue && code == LootEventCode.Value)
        {
            var loot = LootEventParser.Parse(parameters, _activeCharacter(), "", DateTimeOffset.UtcNow);
            if (loot is not null) _ = _bus.PublishAsync(loot);
        }

        if (code != NewCharacterEventCode) return;
        var name = parameters.TryGetValue(1, out var rawName)
            ? rawName as string ?? (rawName as byte[] is { } bytes ? Encoding.UTF8.GetString(bytes) : "")
            : "";
        if (name.Length == 0) return;

        var playerId = parameters.TryGetValue(7, out var rawId) ? Convert.ToString(rawId, CultureInfo.InvariantCulture) ?? "" : "";
        var guild = parameters.TryGetValue(8, out var rawGuild) ? rawGuild as string : null;
        var server = _server();
        var timestamp = DateTimeOffset.UtcNow;

        _ = _bus.PublishAsync(new CharacterDetectedEvent(name, playerId, guild, server, timestamp));
        CharacterChanged?.Invoke(this, new CharacterChangedEventArgs(name));
    }
}
