// Synthetic Photon payloads for the Statistics Analysis (GPL-3.0) character identity
// paths. No Npcap, raw socket, network or game process; no real user data.
//
// Framing and parameter-table layout mirror the documented builders in
// LiveCapturePipelineTests.cs (BuildReliablePacket / WriteParameterTable /
// EncodeString / WriteCompressedUInt64) and PhotonParserTests.cs.
using System.Buffers.Binary;
using System.Text;
using AlbionProfit.App.Capture;
using AlbionProfit.App.Journal;
using AlbionProfit.App.Profile;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class LiveCharacterDetectionTests
{
    private const short PeerId = unchecked((short)0xF100);
    private const int Challenge = 123456;

    private const byte TypeString = 7;
    private const byte TypeNull = 8;
    private const byte TypeCompressedInt = 9;
    private const byte TypeByteArray = 67;

    private enum MessageType : byte
    {
        OperationResponse = 3,
        Event = 4
    }

    [Fact]
    public void JoinResponseCode2Key2SetsTheCharacterThroughTheSingleSwitchPath()
    {
        Assert.Equal((byte)34, CaptureReceiver.NewCharacterEventCode);
        Assert.Equal((byte)2, CaptureReceiver.JoinOperationCode);
        Assert.Equal((byte)1, CaptureReceiver.NewCharacterNameParameterKey);
        Assert.Equal((byte)2, CaptureReceiver.JoinUsernameParameterKey);

        var bus = new RecordingBus();
        var changed = new List<string>();
        var receiver = new CaptureReceiver(bus);
        receiver.CharacterChanged += (_, e) => changed.Add(e.CharacterName);

        receiver.ReceivePacket(BuildJoinResponsePacket("Alice", "alice-id", "Guild"));

        Assert.Equal(["Alice"], changed);
        Assert.Equal("Alice", receiver.JoinUsername);
        var detected = Assert.Single(bus.Published.OfType<CharacterDetectedEvent>());
        Assert.Equal("Alice", detected.Name);
        Assert.Equal("alice-id", detected.PlayerId);
        Assert.Equal("Guild", detected.GuildName);
        Assert.Equal("europe", detected.Server);
    }

    [Fact]
    public void JoinResponseDecodesUtf8BytesAndPrimitiveUsernames()
    {
        var bus = new RecordingBus();
        var changed = new List<string>();
        var receiver = new CaptureReceiver(bus);
        receiver.CharacterChanged += (_, e) => changed.Add(e.CharacterName);

        receiver.ReceivePacket(BuildOperationResponsePacket(CaptureReceiver.JoinOperationCode,
            (2, TypeByteArray, EncodeByteArray(Encoding.UTF8.GetBytes("Bob")))));
        Assert.Equal(["Bob"], changed);
        Assert.Equal("Bob", receiver.JoinUsername);
        Assert.Equal("Bob", Assert.Single(bus.Published.OfType<CharacterDetectedEvent>()).Name);

        receiver.ReceivePacket(BuildOperationResponsePacket(CaptureReceiver.JoinOperationCode,
            (2, TypeCompressedInt, EncodeCompressedInt(4242))));
        Assert.Equal(["Bob", "4242"], changed);
        Assert.Equal("4242", receiver.JoinUsername);
        Assert.Equal("4242", bus.Published.OfType<CharacterDetectedEvent>().Last().Name);
    }

    [Fact]
    public void Event34GatesLocalSpawnAgainstJoinUsernameAndIgnoresOtherPlayers()
    {
        var bus = new RecordingBus();
        var changed = new List<string>();
        var receiver = new CaptureReceiver(bus);
        receiver.CharacterChanged += (_, e) => changed.Add(e.CharacterName);

        receiver.ReceivePacket(BuildJoinResponsePacket("Alice"));
        Assert.Equal(["Alice"], changed);

        // Another player spawning in the same zone must never switch our identity.
        receiver.ReceivePacket(BuildCharacterEventPacket("Stranger", "stranger-id", "OtherGuild"));
        Assert.Equal(["Alice"], changed);
        Assert.Single(bus.Published.OfType<CharacterDetectedEvent>());
        Assert.Equal("Alice", receiver.JoinUsername);

        // Only the joined username (case-insensitive per SA) switches the active character.
        receiver.ReceivePacket(BuildCharacterEventPacket("ALICE", "alice-id", "Guild"));
        Assert.Equal(["Alice", "ALICE"], changed);
        var detected = bus.Published.OfType<CharacterDetectedEvent>().Last();
        Assert.Equal("ALICE", detected.Name);
        Assert.Equal("alice-id", detected.PlayerId);
        Assert.Equal("Guild", detected.GuildName);
    }

    [Fact]
    public void Event34WithoutPriorJoinIsTheStartupFallback()
    {
        var bus = new RecordingBus();
        var changed = new List<string>();
        var receiver = new CaptureReceiver(bus);
        receiver.CharacterChanged += (_, e) => changed.Add(e.CharacterName);

        // The app can attach without having seen the Join operation. Per SA, the first
        // NewCharacter event is accepted as the local player's spawn and becomes the
        // gate for later spawns until a JoinResponse arrives and overwrites the anchor.
        receiver.ReceivePacket(BuildCharacterEventPacket("Bob", "bob-id", "Guild"));
        Assert.Equal(["Bob"], changed);
        Assert.Equal("Bob", receiver.JoinUsername);
        Assert.Equal("Bob", Assert.Single(bus.Published.OfType<CharacterDetectedEvent>()).Name);

        receiver.ReceivePacket(BuildCharacterEventPacket("Intruder", "intruder-id", "OtherGuild"));
        Assert.Equal(["Bob"], changed);
        Assert.Single(bus.Published.OfType<CharacterDetectedEvent>());
    }

    [Fact]
    public async Task BackendProviderJoinResponseSwitchesTheRealCharacterSession()
    {
        var root = Path.Combine(Path.GetTempPath(), $"albionprofit-join-detection-{Guid.NewGuid():N}");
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
            var changed = new List<string>();
            var receiver = new CaptureReceiver(bus, () => tracker.CurrentCharacter, () => "europe",
                () => tracker.CurrentIdentity);
            // Mirrors AppServices.cs:417 - the direct CharacterChanged event is the
            // single authoritative switch path, never a bus subscription.
            var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.CharacterSwitched += (_, e) =>
            {
                if (e.CharacterName == "Bob") switched.TrySetResult();
            };
            receiver.CharacterChanged += async (_, e) =>
            {
                changed.Add(e.CharacterName);
                try { await tracker.DetectedChangeAsync(e.CharacterName).ConfigureAwait(false); }
                catch (Exception exception) { CaptureLog.WriteError(typeof(LiveCharacterDetectionTests), exception); }
            };

            using var backend = new FakeCaptureBackend();
            using var provider = new BackendPacketProvider(backend, receiver.ReceivePacket);
            Assert.True(provider.Start().Success);

            // Already logged in when the app starts: the game sends Join on connect, so
            // this response fires even though no character spawn event has been seen.
            backend.Emit(BuildJoinResponsePacket("Bob", "bob-id", "Guild"));
            await switched.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(["Bob"], changed);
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
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // Parameter table for JoinResponse: operation 2, response key 2 = username,
    // optional keys 7 = playerId, 8 = guild (same layout as NewCharacter when present).
    private static byte[] BuildJoinResponsePacket(string username, string? playerId = null, string? guild = null)
    {
        var parameters = new List<(byte Key, byte TypeCode, byte[] Value)>
        {
            (2, TypeString, EncodeString(username))
        };
        if (playerId is not null) parameters.Add((7, TypeString, EncodeString(playerId)));
        if (guild is not null) parameters.Add((8, TypeString, EncodeString(guild)));
        return BuildOperationResponsePacket(CaptureReceiver.JoinOperationCode, [.. parameters]);
    }

    // NewCharacterEvent: event 34, parameter key 1 = name, 7 = playerId, 8 = guild.
    private static byte[] BuildCharacterEventPacket(string name, string playerId, string guild)
    {
        var payload = new List<byte> { (byte)MessageType.Event, CaptureReceiver.NewCharacterEventCode };
        WriteParameterTable(payload,
            (1, TypeString, EncodeString(name)),
            (7, TypeString, EncodeString(playerId)),
            (8, TypeString, EncodeString(guild)));
        return BuildReliablePacket(payload.ToArray());
    }

    private static byte[] BuildOperationResponsePacket(byte code,
        params (byte Key, byte TypeCode, byte[] Value)[] parameters)
    {
        var payload = new List<byte> { (byte)MessageType.OperationResponse, code, 0, 0, TypeNull };
        WriteParameterTable(payload, parameters);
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

    private static byte[] EncodeString(string value) => EncodeByteArray(Encoding.UTF8.GetBytes(value));

    private static byte[] EncodeByteArray(byte[] bytes)
    {
        var result = new List<byte>(bytes.Length + 1);
        WriteCompressedUInt64(result, (uint)bytes.Length);
        result.AddRange(bytes);
        return [.. result];
    }

    private static byte[] EncodeCompressedInt(int value) =>
        EncodeZigZag((uint)((value << 1) ^ (value >> 31)));

    private static byte[] EncodeZigZag(uint value)
    {
        var result = new List<byte>(5);
        WriteCompressedUInt64(result, value);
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

        public CaptureStartResult Start(Action<byte[]> onPayload)
        {
            PayloadCallback = onPayload ?? throw new ArgumentNullException(nameof(onPayload));
            return CaptureStartResult.Ok(1);
        }

        public void Stop() { }

        public void Emit(byte[] payload) => PayloadCallback?.Invoke(payload);

        public void Dispose() { }
    }

    private sealed class RecordingBus : IEventBus
    {
        private readonly List<object> _published = [];

        public IReadOnlyList<object> Published => _published;

        public void Subscribe<T>(Action<T> handler) { }

        public void Subscribe<T>(Func<T, Task> handler) { }

        public Task PublishAsync<T>(T domainEvent, CancellationToken cancellationToken = default)
        {
            _published.Add(domainEvent!);
            return Task.CompletedTask;
        }
    }
}
