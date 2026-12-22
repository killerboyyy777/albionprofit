// End-to-end capture pipeline exercise over synthetic Photon payloads, with no
// Npcap, raw socket, network or game process.
//
// Payload sources (all documented in this repository):
// - Photon framing and command layout: tests/AlbionProfit.Tests/PhotonParserTests.cs
//   (BuildPhotonPacket / BuildReliableResponsePayload / WriteCompressedUInt32) and
//   src/AlbionProfit.App/Capture/PhotonPackageParser/PhotonParser.cs.
// - Character detection event code 29 and parameter keys 1 (name), 7 (player id),
//   8 (guild): CaptureReceiver.NewCharacterEventCode / OnEvent, also raised by
//   tests/AlbionProfit.Tests/SoakStampingTests.cs:209.
// - Market order operation code 66 and parameter keys 0..6 (plus 7 auction id and
//   8 expiry): CapturePipelineTests.MarketOrderDecoderReadsTheDocumentedSyntheticLayout
//   and MarketOrderEventDecoder. The live game code/layout still needs in-game validation.
// - Mail-infos (50) and mail-read (51) operation codes and mail body layout
//   QUANTITY|ITEM|TOTAL_PRICE|UNIT_PRICE: Wave4ParsingTests.cs and SoakStampingTests.cs,
//   adapted from Statistics Analysis (GPL-3.0).
using System.Buffers.Binary;
using System.Text;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class LiveCapturePipelineTests
{
    private const short PeerId = unchecked((short)0xF100);
    private const int Challenge = 123456;

    private const byte TypeString = 7;
    private const byte TypeNull = 8;
    private const byte TypeCompressedInt = 9;
    private const byte TypeCompressedLong = 10;
    private const byte TypeStringArray = 71;
    private const byte TypeCompressedLongArray = 74;

    private enum MessageType : byte
    {
        OperationResponse = 3,
        Event = 4
    }

    [Fact]
    public void BackendProviderStartWiresCallbackRaisesDetectionOnceAndRuns()
    {
        using var backend = new FakeCaptureBackend();
        var received = new List<byte[]>();
        using var provider = new BackendPacketProvider(backend, payload => received.Add(payload));
        var detections = 0;
        provider.GameDataDetected += (_, _) => detections++;

        var result = provider.Start();

        Assert.True(result.Success);
        Assert.True(provider.IsRunning);
        Assert.Equal(1, backend.StartCalls);
        Assert.NotNull(backend.PayloadCallback);
        Assert.Equal(1, detections);

        // Detection is latched until a Stop/Start cycle.
        provider.ReportGameDataDetected();
        provider.ReportGameDataDetected();
        Assert.Equal(1, detections);
        Assert.Empty(received);

        var characterPacket = BuildCharacterEventPacket("Bob", "bob-id", "Guild");
        backend.Emit(characterPacket);
        Assert.Equal(characterPacket, Assert.Single(received));
    }

    [Fact]
    public async Task CharacterPayloadThroughBackendSwitchesTheRealSession()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-live-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var profiles = new ProfileStore(Path.Combine(root, "profile.db"));
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Alice" });
            await profiles.SaveCharacterAsync(new CharacterProfile { Name = "Bob" });
            await profiles.SetActiveAsync("Alice");
            var state = await profiles.LoadStateAsync();
            var viewModel = new ProfileViewModel(profiles, state);
            await using var journal = new JournalStore(Path.Combine(root, "journal.db"));
            using var tracker = new CharacterSessionTracker(profiles, viewModel, journal, () => { });
            await tracker.StartWithCharacterAsync("Alice");

            var bus = new RecordingBus();
            var statuses = new List<CaptureStatusEvent>();
            var changedNames = new List<string>();
            var receiver = new CaptureReceiver(bus, () => tracker.CurrentCharacter, () => "europe",
                () => tracker.CurrentIdentity);
            receiver.CharacterChanged += (_, e) => changedNames.Add(e.CharacterName);

            // Mirrors AppServices.cs:417 - the single authoritative switch path is the
            // direct CharacterChanged event, never a bus subscription.
            var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.CharacterSwitched += (_, e) =>
            {
                if (e.CharacterName == "Bob") switched.TrySetResult();
            };
            receiver.CharacterChanged += async (_, e) =>
            {
                try { await tracker.DetectedChangeAsync(e.CharacterName).ConfigureAwait(false); }
                catch (Exception exception) { CaptureLog.WriteError(typeof(LiveCapturePipelineTests), exception); }
            };

            using var backend = new FakeCaptureBackend();
            var provider = new BackendPacketProvider(backend, receiver.ReceivePacket);
            using var host = new CaptureHost(bus, receiver);
            host.StatusChanged += (_, status) => statuses.Add(status);
            host.RegisterProvider(CaptureProviderKind.Npcap, () => provider);
            host.SelectedProvider = CaptureProviderKind.Npcap;

            Assert.True(host.Start().Success);
            Assert.True(host.IsRunning);
            Assert.Equal(1, backend.StartCalls);
            Assert.NotNull(backend.PayloadCallback);
            Assert.Contains(statuses, status => status.GameDataDetected && status.IsRunning);

            backend.Emit(BuildCharacterEventPacket("Bob", "bob-id", "Guild"));
            await switched.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(["Bob"], changedNames);
            Assert.Equal("Bob", tracker.CurrentCharacter);
            Assert.NotEmpty(tracker.CurrentSessionId);
            Assert.Equal("Bob", (await profiles.LoadStateAsync()).Active?.Name);
            Assert.NotNull(await journal.GetOpenSessionAsync("Bob"));
            Assert.Null(await journal.GetOpenSessionAsync("Alice"));
            var detected = Assert.Single(bus.Published.OfType<CharacterDetectedEvent>());
            Assert.Equal("Bob", detected.Name);
            Assert.Equal("bob-id", detected.PlayerId);
            Assert.Equal("Guild", detected.GuildName);
            Assert.Equal("europe", detected.Server);

            host.Stop();
            Assert.False(host.IsRunning);
            var publishedBeforeStop = bus.Published.Count;
            backend.Emit(BuildCharacterEventPacket("Alice", "alice-id", "Guild"));
            Assert.Equal(publishedBeforeStop, bus.Published.Count);
            Assert.Equal("Bob", tracker.CurrentCharacter);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task TradePayloadPublishesDecodeStampedEventAfterLaterSwitch()
    {
        var bus = new RecordingBus();
        bus.HoldDeliveries();
        var identity = ("Alice", "session-1");
        var receiver = new CaptureReceiver(bus, () => identity.Item1, () => "europe", () => identity)
        {
            MailInfosOperationCode = 50,
            MailReadOperationCode = 51
        };
        receiver.CharacterChanged += (_, e) => identity = (e.CharacterName, "session-2");

        using var backend = new FakeCaptureBackend();
        using var provider = new BackendPacketProvider(backend, receiver.ReceivePacket);
        Assert.True(provider.Start().Success);

        // Mail-infos sets the "sale" direction for mail 9001 before the body arrives.
        backend.Emit(BuildMailInfosResponsePacket("9001", "sale"));
        backend.Emit(BuildMailReadResponsePacket("9001", "2|T4_CLOTH|1000|500"));
        Assert.Empty(bus.Published); // deliveries are held, mimicking a queued bounded bus

        // Character switch happens before any queued delivery is processed.
        backend.Emit(BuildCharacterEventPacket("Bob", "bob-id", "Guild"));
        Assert.Equal(("Bob", "session-2"), identity);
        await bus.ReleaseDeliveriesAsync();

        var trade = Assert.Single(bus.Published.OfType<TradeEvent>());
        Assert.Equal("Alice", trade.Character);
        Assert.Equal("session-1", trade.SessionId);
        Assert.Equal("sale", trade.Kind);
        Assert.Equal("T4_CLOTH", trade.ItemId);
        Assert.Equal(2, trade.Quantity);
        Assert.Equal(500, trade.PricePerUnit);
        Assert.Equal("9001", trade.MailId);
        Assert.True(EventStampGuard.IsDecoded(trade));
        Assert.Equal("Bob", Assert.Single(bus.Published.OfType<CharacterDetectedEvent>()).Name);
    }

    [Fact]
    public async Task MarketOrderPayloadPublishesOrderWithDecodeTimeCharacter()
    {
        var bus = new RecordingBus();
        bus.HoldDeliveries();
        var identity = ("Alice", "session-1");
        var receiver = new CaptureReceiver(bus, () => identity.Item1, () => "europe", () => identity)
        {
            Orders = { OperationCode = 66 }
        };
        receiver.CharacterChanged += (_, e) => identity = (e.CharacterName, "session-2");

        using var backend = new FakeCaptureBackend();
        using var provider = new BackendPacketProvider(backend, receiver.ReceivePacket);
        Assert.True(provider.Start().Success);

        backend.Emit(BuildMarketOrderResponsePacket());
        backend.Emit(BuildCharacterEventPacket("Bob", "bob-id", "Guild"));
        Assert.Equal(("Bob", "session-2"), identity);
        await bus.ReleaseDeliveriesAsync();

        var order = Assert.Single(bus.Published.OfType<MarketOrderEvent>());
        Assert.Equal("T4_CLOTH", order.ItemId);
        Assert.Equal("Bridgewatch", order.City);
        Assert.Equal(1, order.Quality);
        Assert.Equal(500, order.SellPrice);
        Assert.Equal(3, order.SellAmount);
        Assert.Equal(700, order.BuyPrice);
        Assert.Equal(4, order.BuyAmount);
        Assert.Equal(123456, order.Id);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 11, 0, 0, TimeSpan.Zero), order.Expires);
        Assert.Equal("Alice", order.Character);
        Assert.Equal("Bob", Assert.Single(bus.Published.OfType<CharacterDetectedEvent>()).Name);
    }

    [Fact]
    public void StopAndDisposeAreIdempotentAndEndDelivery()
    {
        using var backend = new FakeCaptureBackend();
        var bus = new RecordingBus();
        var receiver = new CaptureReceiver(bus, () => "Alice")
        {
            MailReadOperationCode = 51
        };
        using var provider = new BackendPacketProvider(backend, receiver.ReceivePacket);
        Assert.True(provider.Start().Success);
        backend.Emit(BuildCharacterEventPacket("Bob", "bob-id", "Guild"));
        Assert.Single(bus.Published);

        provider.Stop();
        provider.Stop();
        Assert.False(provider.IsRunning);
        var afterStop = bus.Published.Count;
        backend.Emit(BuildCharacterEventPacket("Bob", "bob-id", "Guild"));
        backend.Emit(BuildMailReadResponsePacket("9001", "2|T4_CLOTH|1000|500"));
        Assert.Equal(afterStop, bus.Published.Count);

        provider.Dispose();
        provider.Dispose();
        Assert.Equal(1, backend.DisposeCalls);
        Assert.False(provider.IsRunning);
        backend.Emit(BuildCharacterEventPacket("Bob", "bob-id", "Guild"));
        Assert.Equal(afterStop, bus.Published.Count);
    }

    // Character event code CaptureReceiver.NewCharacterEventCode (29); parameter keys
    // 1=name, 7=playerId, 8=guild per CaptureReceiver.OnEvent.
    private static byte[] BuildCharacterEventPacket(string name, string playerId, string guild)
    {
        var payload = new List<byte> { (byte)MessageType.Event, CaptureReceiver.NewCharacterEventCode };
        WriteParameterTable(payload,
            (1, TypeString, EncodeString(name)),
            (7, TypeString, EncodeString(playerId)),
            (8, TypeString, EncodeString(guild)));
        return BuildReliablePacket(payload.ToArray());
    }

    // Synthetic market-order layout documented by
    // CapturePipelineTests.MarketOrderDecoderReadsTheDocumentedSyntheticLayout.
    private static byte[] BuildMarketOrderResponsePacket()
    {
        var payload = new List<byte> { (byte)MessageType.OperationResponse, 66, 0, 0, TypeNull };
        WriteParameterTable(payload,
            (0, TypeString, EncodeString("T4_CLOTH")),
            (1, TypeString, EncodeString("Bridgewatch")),
            (2, TypeCompressedInt, EncodeCompressedInt(1)),
            (3, TypeCompressedLong, EncodeCompressedLong(500)),
            (4, TypeCompressedLong, EncodeCompressedLong(3)),
            (5, TypeCompressedLong, EncodeCompressedLong(700)),
            (6, TypeCompressedLong, EncodeCompressedLong(4)),
            (7, TypeCompressedLong, EncodeCompressedLong(123456)),
            (8, TypeString, EncodeString("2026-12-18T11:00:00Z")));
        return BuildReliablePacket(payload.ToArray());
    }

    private static byte[] BuildMailInfosResponsePacket(string mailId, string type)
    {
        var payload = new List<byte> { (byte)MessageType.OperationResponse, 50, 0, 0, TypeNull };
        WriteParameterTable(payload,
            (3, TypeCompressedLongArray, EncodeCompressedLongArray([long.Parse(mailId)])),
            (7, TypeStringArray, EncodeStringArray(["Bridgewatch order"])),
            (11, TypeStringArray, EncodeStringArray([type])),
            (12, TypeCompressedLongArray, EncodeCompressedLongArray([1_795_000_000_000L])));
        return BuildReliablePacket(payload.ToArray());
    }

    private static byte[] BuildMailReadResponsePacket(string mailId, string body)
    {
        var payload = new List<byte> { (byte)MessageType.OperationResponse, 51, 0, 0, TypeNull };
        WriteParameterTable(payload,
            (0, TypeString, EncodeString(mailId)),
            (1, TypeString, EncodeString(body)));
        return BuildReliablePacket(payload.ToArray());
    }

    private static void WriteParameterTable(List<byte> target,
        params (byte Key, byte TypeCode, byte[] Value)[] parameters)
    {
        target.Add((byte)parameters.Length);
        foreach (var (key, typeCode, value) in parameters)
        {
            target.Add(key);
            target.Add(typeCode);
            target.AddRange(value);
        }
    }

    private static byte[] EncodeString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var result = new List<byte>(bytes.Length + 1);
        WriteCompressedUInt64(result, (uint)bytes.Length);
        result.AddRange(bytes);
        return [.. result];
    }

    private static byte[] EncodeCompressedInt(int value) =>
        EncodeZigZag((uint)((value << 1) ^ (value >> 31)));

    private static byte[] EncodeCompressedLong(long value) =>
        EncodeZigZag((ulong)((value << 1) ^ (value >> 31)));

    private static byte[] EncodeZigZag(uint value)
    {
        var result = new List<byte>(5);
        WriteCompressedUInt64(result, value);
        return [.. result];
    }

    private static byte[] EncodeZigZag(ulong value)
    {
        var result = new List<byte>(10);
        WriteCompressedUInt64(result, value);
        return [.. result];
    }

    private static byte[] EncodeCompressedLongArray(long[] values)
    {
        var result = new List<byte>();
        WriteCompressedUInt64(result, (uint)values.Length);
        foreach (var value in values) result.AddRange(EncodeCompressedLong(value));
        return [.. result];
    }

    private static byte[] EncodeStringArray(string[] values)
    {
        var result = new List<byte>();
        WriteCompressedUInt64(result, (uint)values.Length);
        foreach (var value in values) result.AddRange(EncodeString(value));
        return [.. result];
    }

    private static void WriteCompressedUInt64(List<byte> target, ulong value)
    {
        do
        {
            var current = (byte)(value & 0x7FUL);
            value >>= 7;
            if (value != 0) current |= 0x80;
            target.Add(current);
        } while (value != 0);
    }

    // Same header and SendReliable command framing as PhotonParserTests.BuildPhotonPacket.
    private static byte[] BuildReliablePacket(byte[] messagePayload)
    {
        var command = new byte[1 + messagePayload.Length];
        messagePayload.CopyTo(command, 1); // command[0] is the reserved byte skipped by the parser
        const byte sendReliable = 6;
        const byte channel = 1;
        const int sequence = 1;
        var commandLength = 12 + command.Length;
        var packet = new byte[12 + commandLength];

        BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(0, 2), PeerId);
        packet[2] = 0; // no CRC, not encrypted
        packet[3] = 1; // one command
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4, 4), 1000);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8, 4), Challenge);

        var commandOffset = 12;
        packet[commandOffset] = sendReliable;
        packet[commandOffset + 1] = channel;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(commandOffset + 4, 4), commandLength);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(commandOffset + 8, 4), sequence);
        command.CopyTo(packet.AsSpan(commandOffset + 12));
        return packet;
    }

    private sealed class FakeCaptureBackend : ICaptureBackend
    {
        public Action<byte[]>? PayloadCallback { get; private set; }

        public int StartCalls { get; private set; }

        public int StopCalls { get; private set; }

        public int DisposeCalls { get; private set; }

        private bool _running;

        public CaptureStartResult Start(Action<byte[]> onPayload)
        {
            StartCalls++;
            PayloadCallback = onPayload ?? throw new ArgumentNullException(nameof(onPayload));
            _running = true;
            return CaptureStartResult.Ok(1);
        }

        public void Stop()
        {
            StopCalls++;
            _running = false;
        }

        public void Emit(byte[] payload)
        {
            // A real backend stops delivering captured traffic once stopped.
            if (_running) PayloadCallback?.Invoke(payload);
        }

        public void Dispose()
        {
            DisposeCalls++;
            _running = false;
        }
    }

    private sealed class RecordingBus : IEventBus
    {
        private readonly object _gate = new();
        private readonly List<object> _published = [];
        private readonly List<Task> _held = [];
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _hold;

        public IReadOnlyList<object> Published
        {
            get { lock (_gate) return [.. _published]; }
        }

        public void HoldDeliveries()
        {
            lock (_gate) _hold = true;
        }

        public async Task ReleaseDeliveriesAsync()
        {
            Task[] held;
            lock (_gate)
            {
                _hold = false;
                held = [.. _held];
                _held.Clear();
            }
            _release.TrySetResult();
            await Task.WhenAll(held).ConfigureAwait(false);
        }

        public void Subscribe<T>(Action<T> handler) { }

        public void Subscribe<T>(Func<T, Task> handler) { }

        public Task PublishAsync<T>(T domainEvent, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_hold)
                {
                    var pending = _release.Task.ContinueWith(_ =>
                    {
                        lock (_gate) _published.Add(domainEvent!);
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                    _held.Add(pending);
                    return pending;
                }
                _published.Add(domainEvent!);
                return Task.CompletedTask;
            }
        }
    }
}
