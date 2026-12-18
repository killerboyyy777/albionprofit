// Ported/adapted from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis),
// StatisticsAnalysisTool.UnitTests/PhotonPackageParser/PhotonParserTests.cs, GPL-3.0.
// NUnit/FluentAssertions replaced with xUnit; synthetic packet builders preserved.
using System.Buffers.Binary;
using AlbionProfit.App.Capture.PhotonPackageParser;
using AlbionProfit.App.Capture.Protocol18.Photon;
using Xunit;

namespace AlbionProfit.Tests;

public sealed class PhotonParserTests
{
    private const short PeerId = unchecked((short)0xF100);
    private const int Challenge = 123456;

    [Fact]
    public void CoalescedPacketsProduceEveryResponse()
    {
        var parser = new TestPhotonParser();
        var first = BuildOperationResponsePacket(174, false);
        var second = BuildOperationResponsePacket(176, true);

        parser.ReceivePacket([.. first, .. second]);

        Assert.Equal(new byte[] { 174, 176 }, parser.ResponseOperationCodes);
    }

    [Fact]
    public void OutOfOrderFragmentsReassembleOnce()
    {
        var parser = new TestPhotonParser();
        var expected = Enumerable.Range(0, 40_000).Select(index => (byte)(index % 251)).ToArray();
        var reliable = BuildReliableResponsePayload(174, expected);
        var fragments = BuildFragmentPackets(reliable, 900, 4000, 1);

        parser.ReceivePacket(fragments[^1]);
        parser.ReceivePacket(fragments[^1]);
        for (var index = fragments.Count - 2; index >= 0; index--) parser.ReceivePacket(fragments[index]);

        Assert.Equal(new byte[] { 174 }, parser.ResponseOperationCodes);
        var single = Assert.Single(parser.ResponseParameters);
        Assert.Equal(expected, (byte[])single[1]);
    }

    [Fact]
    public void SameSequenceOnDifferentChannelsStaysSeparate()
    {
        var parser = new TestPhotonParser();
        var first = BuildFragmentPackets(
            BuildReliableResponsePayload(174, Enumerable.Repeat((byte)1, 4_000).ToArray()), 700, 5000, 1);
        var second = BuildFragmentPackets(
            BuildReliableResponsePayload(176, Enumerable.Repeat((byte)2, 4_000).ToArray()), 700, 5000, 2);

        for (var index = 0; index < first.Count; index++)
        {
            parser.ReceivePacket(first[index]);
            parser.ReceivePacket(second[index]);
        }

        Assert.Equal(new byte[] { 174, 176 }, parser.ResponseOperationCodes);
    }

    [Fact]
    public void MissingFragmentDoesNotEmitPartialResponse()
    {
        var parser = new TestPhotonParser();
        var fragments = BuildFragmentPackets(BuildReliableResponsePayload(174, new byte[5_000]), 700, 6000, 1);
        for (var index = 0; index < fragments.Count; index++)
            if (index != 2) parser.ReceivePacket(fragments[index]);

        Assert.Empty(parser.ResponseOperationCodes);
    }

    [Fact]
    public void TruncatedCommandIsRejectedByTheFramer()
    {
        var packet = BuildOperationResponsePacket(174, false);

        Assert.False(PhotonPacketFramer.TryReadPacketLength(packet.AsSpan(0, packet.Length - 1), out var length));
        Assert.Equal(0, length);
    }

    [Fact]
    public void MalformedOperationPayloadIsDroppedWithoutThrowing()
    {
        var parser = new TestPhotonParser();
        // Framing is valid, but the parameter table carries an unsupported type code (255),
        // so the deserializer throws. The parser must swallow it, not fault the capture thread.
        byte[] payload = [0, 3, 174, 0, 0, 8, 1, 0, 255];
        var packet = BuildPhotonPacket(6, 1, payload, 1, false);

        var exception = Record.Exception(() => parser.ReceivePacket(packet));

        Assert.Null(exception);
        Assert.Empty(parser.ResponseOperationCodes);
    }

    private static byte[] BuildOperationResponsePacket(byte code, bool useCrc) =>
        BuildPhotonPacket(6, 1, BuildReliableResponsePayload(code, null), 1, useCrc);

    private static byte[] BuildReliableResponsePayload(byte operationCode, byte[]? data)
    {
        var payload = new List<byte> { 0, 3, operationCode, 0, 0, 8 };
        if (data is null)
        {
            payload.Add(0);
            return payload.ToArray();
        }
        payload.Add(1);
        payload.Add(1);
        payload.Add(67);
        WriteCompressedUInt32(payload, checked((uint)data.Length));
        payload.AddRange(data);
        return payload.ToArray();
    }

    private static IReadOnlyList<byte[]> BuildFragmentPackets(byte[] total, int fragmentSize, int startSequence, byte channel)
    {
        var count = (total.Length + fragmentSize - 1) / fragmentSize;
        var result = new List<byte[]>(count);
        for (var number = 0; number < count; number++)
        {
            var offset = number * fragmentSize;
            var length = Math.Min(fragmentSize, total.Length - offset);
            var command = new byte[5 * sizeof(int) + length];
            BinaryPrimitives.WriteInt32BigEndian(command.AsSpan(0, 4), startSequence);
            BinaryPrimitives.WriteInt32BigEndian(command.AsSpan(4, 4), count);
            BinaryPrimitives.WriteInt32BigEndian(command.AsSpan(8, 4), number);
            BinaryPrimitives.WriteInt32BigEndian(command.AsSpan(12, 4), total.Length);
            BinaryPrimitives.WriteInt32BigEndian(command.AsSpan(16, 4), offset);
            total.AsSpan(offset, length).CopyTo(command.AsSpan(20));
            result.Add(BuildPhotonPacket(8, channel, command, number + 1, false));
        }
        return result;
    }

    private static byte[] BuildPhotonPacket(byte commandType, byte channel, byte[] command, int sequence, bool useCrc)
    {
        var headerLength = useCrc ? 16 : 12;
        var commandLength = 12 + command.Length;
        var packet = new byte[headerLength + commandLength];
        BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(0, 2), PeerId);
        packet[2] = useCrc ? (byte)0xCC : (byte)0;
        packet[3] = 1;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4, 4), 1000);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8, 4), Challenge);

        var commandOffset = headerLength;
        packet[commandOffset] = commandType;
        packet[commandOffset + 1] = channel;
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(commandOffset + 4, 4), commandLength);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(commandOffset + 8, 4), sequence);
        command.CopyTo(packet.AsSpan(commandOffset + 12));

        if (useCrc)
        {
            var crc = CrcCalculator.Calculate(packet, 12, sizeof(int));
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(12, 4), crc);
        }
        return packet;
    }

    private static void WriteCompressedUInt32(List<byte> target, uint value)
    {
        do
        {
            var current = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) current |= 0x80;
            target.Add(current);
        } while (value != 0);
    }

    private sealed class TestPhotonParser : PhotonParser
    {
        public List<byte> ResponseOperationCodes { get; } = [];

        public List<Dictionary<byte, object>> ResponseParameters { get; } = [];

        protected override void OnRequest(byte operationCode, Dictionary<byte, object> parameters) { }

        protected override void OnResponse(byte operationCode, short returnCode, string debugMessage,
            Dictionary<byte, object> parameters)
        {
            ResponseOperationCodes.Add(operationCode);
            ResponseParameters.Add(parameters);
        }

        protected override void OnEvent(byte code, Dictionary<byte, object> parameters) { }
    }
}
