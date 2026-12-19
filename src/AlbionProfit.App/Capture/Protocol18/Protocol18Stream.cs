// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.Protocol18;
public class Protocol18Stream : Stream
{
    private byte[] _buffer;
    private int _position;
    private int _length;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => _length;

    public Protocol18Stream(int size = 0)
    {
        _buffer = new byte[size];
    }

    public Protocol18Stream(byte[] buffer)
    {
        _buffer = buffer;
        _length = buffer.Length;
    }

    public override long Position
    {
        get => _position;
        set
        {
            if (value < 0 || value > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(value), "Position must be within the buffer range.");
            _position = (int) value;
            if (_length < _position)
            {
                _length = _position;
                ExpandIfNeeded(_length);
            }
        }
    }

    public int Capacity => _buffer.Length;

    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int dif = _length - _position;
        if (dif <= 0)
        {
            return 0;
        }
        if (count > dif)
        {
            count = dif;
        }
        Buffer.BlockCopy(_buffer, _position, buffer, offset, count);
        _position += count;

        return count;
    }

    public override int ReadByte()
    {
        if (_position >= _length)
        {
            return -1;
        }
        byte[] array = _buffer;
        int result = array[_position];
        _position++;

        return result;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => (long) _position + offset,
            SeekOrigin.End => (long) _length + offset,
            _ => throw new ArgumentException("Invalid seek origin", nameof(origin))
        };
        // Streams allow seeking past the end; validation only guards the addressable range.
        if (target < 0 || target > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(offset), "Seek position is outside the buffer range.");
        _position = (int) target;
        if (_length < _position)
        {
            _length = _position;
            ExpandIfNeeded(_length);
        }
        return _position;
    }

    public override void SetLength(long value)
    {
        if (value < 0 || value > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(value), "Length must be within the buffer range.");
        _length = (int) value;
        ExpandIfNeeded(_length);
        if (_position > _length)
        {
            _position = _length;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (offset < 0 || count < 0 || offset > buffer.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count), "Write range is outside the buffer.");
        long end = (long) _position + count;
        if (end > int.MaxValue)
            throw new IOException("Write would exceed the maximum buffer size.");
        ExpandIfNeeded(end);
        if (end > _length)
        {
            _length = (int) end;
        }
        Buffer.BlockCopy(buffer, offset, _buffer, _position, count);
        _position = (int) end;
    }

    internal ReadOnlySpan<byte> RemainingSpan => _position >= _length
        ? ReadOnlySpan<byte>.Empty
        : _buffer.AsSpan(_position, _length - _position);

    internal void Advance(int count)
    {
        if (count < 0 || count > _length - _position)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _position += count;
    }

    internal static int GrowCapacity(int capacity, long requiredSize)
    {
        var doubled = Math.Max(1L, (long) capacity * 2);
        return (int) Math.Min(Math.Max(doubled, requiredSize), int.MaxValue);
    }

    private void ExpandIfNeeded(long requiredSize)
    {
        if (requiredSize <= Capacity)
        {
            return;
        }

        // Doubling in a loop overflows to int.MinValue near 2^30 and never terminates.
        // Grow geometrically but clamp to the int addressable range in one step.
        Array.Resize(ref _buffer, GrowCapacity(Capacity, requiredSize));
    }
}