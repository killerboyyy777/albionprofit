// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.Protocol18;

internal ref struct Protocol18Reader
{
    private readonly ReadOnlySpan<byte> _source;

    public Protocol18Reader(ReadOnlySpan<byte> source)
    {
        _source = source;
    }

    public int Position { get; private set; }

    /// <summary>Bytes still available; length prefixes are validated against this.</summary>
    public int Remaining => _source.Length - Position;

    /// <summary>Current nesting level; reset for each freshly-created reader.</summary>
    public int Depth { get; set; }

    /// <summary>Total decoded values in this packet, capped to bound allocation amplification.</summary>
    public int ObjectCount { get; set; }

    public byte ReadByte()
    {
        if (Position >= _source.Length)
        {
            throw new EndOfStreamException("Failed to read a byte from the Protocol18 payload.");
        }

        return _source[Position++];
    }

    public ReadOnlySpan<byte> ReadSpan(int count)
    {
        if (count < 0 || count > _source.Length - Position)
        {
            throw new EndOfStreamException($"Failed to read {count} bytes from the Protocol18 payload.");
        }

        ReadOnlySpan<byte> result = _source.Slice(Position, count);
        Position += count;

        return result;
    }
}