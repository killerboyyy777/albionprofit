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

        // Parameter 7 is the real auction id (albiondata-client lib.MarketOrder.Id).
        // A missing/zero id is left at 0 and the event derives a stable one; the
        // uploader never sends Id=0. Parameter 8 is the real auction expiry; when
        // absent the event carries null and the uploader skips that order instead
        // of substituting the capture time.
        var id = TryNumber(parameters, 7, out var realId) && realId > 0 ? realId : 0;
        var expires = TryExpires(parameters, 8, out var parsedExpires) ? parsedExpires : (DateTimeOffset?)null;

        domainEvent = new MarketOrderEvent(itemId, city, (int)quality, (long)sellPrice, (long)sellAmount,
            (long)buyPrice, (long)buyAmount, timestamp, character, id, expires);
        return true;
    }

    /// <summary>
    /// Market packet expiry is an RFC3339 string (lib.MarketOrder.Expires). Recorded
    /// synthetic layouts also use C# ticks or Unix seconds, both accepted here.
    /// </summary>
    private static bool TryExpires(IReadOnlyDictionary<byte, object> parameters, byte key,
        out DateTimeOffset value)
    {
        value = default;
        if (!parameters.TryGetValue(key, out var raw) || raw is null) return false;

        if (TryText(parameters, key, out var text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value))
            return true;

        if (!TryNumber(parameters, key, out var number)) return false;
        // C# ticks are at least 621355968000000000 (year 0001); anything smaller
        // and positive is treated as Unix seconds.
        if (number >= 621_355_968_000_000_000L)
        {
            try
            {
                value = new DateTimeOffset(number, TimeSpan.Zero);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }
        if (number <= 0 || number > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) return false;
        value = DateTimeOffset.FromUnixTimeSeconds(number);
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
    // Snapshot of the identity that owned the packet at decode time. Stamping here
    // (rather than in the handlers) keeps a queued event attributed to the character
    // that produced it when a switch is processed later on the same bus.
    private readonly Func<(string Character, string SessionId)> _sessionSnapshot;
    private readonly Dictionary<string, string> _mailTypes = new(StringComparer.Ordinal);

    public CaptureReceiver(
        IEventBus bus,
        Func<string>? activeCharacter = null,
        Func<string>? server = null,
        Func<(string Character, string SessionId)>? sessionSnapshot = null)
    {
        _bus = bus ?? throw new ArgumentNullException(nameof(bus));
        _activeCharacter = activeCharacter ?? (() => "");
        _server = server ?? (() => "europe");
        // Headless tests construct the receiver directly without a tracker; they keep
        // the legacy character-only stamp and an empty session, which the handlers
        // treat as "unstamped" and fill from their tracker.
        _sessionSnapshot = sessionSnapshot ?? (() => (_activeCharacter(), ""));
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
            // Capture the identity on the capture thread, before the event is queued.
            var (character, sessionId) = _sessionSnapshot();
            var trade = TradeEventParser.ParseMailBody(ValueText.Decode(body), character, sessionId, now,
                mailId, TradeEventParser.MailKind(mailType));
            if (trade is not null)
            {
                // Marking tells the handler this character/session pair is a real
                // decode stamp, not arbitrary non-empty fields on a hand-built event.
                EventStampGuard.MarkDecoded(trade);
                _ = _bus.PublishAsync(trade);
            }
        }

    }

    protected override void OnEvent(byte code, Dictionary<byte, object> parameters)
    {
        if (LootEventCode.HasValue && code == LootEventCode.Value)
        {
            // Same decode-time snapshot as trades: a later switch cannot reattribute
            // this loot while it waits in the bounded EventBus queue.
            var (character, sessionId) = _sessionSnapshot();
            var loot = LootEventParser.Parse(parameters, character, sessionId, DateTimeOffset.UtcNow);
            if (loot is not null)
            {
                EventStampGuard.MarkDecoded(loot);
                _ = _bus.PublishAsync(loot);
            }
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
