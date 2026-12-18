// Ported from Statistics Analysis (Triky313/AlbionOnline-StatisticsAnalysis), 
// licensed GPL-3.0. Namespace adapted to AlbionProfit.Capture; logic preserved.
namespace AlbionProfit.App.Capture.PhotonPackageParser;

internal sealed class PhotonFragmentAssembly
{
    private readonly int[] _fragmentOffsets;
    private readonly int[] _fragmentLengths;

    public PhotonFragmentAssembly(int totalLength, int fragmentCount, long timestamp)
    {
        TotalLength = totalLength;
        FragmentCount = fragmentCount;
        TotalPayload = new byte[totalLength];
        _fragmentOffsets = new int[fragmentCount];
        _fragmentLengths = new int[fragmentCount];
        Array.Fill(_fragmentOffsets, -1);
        LastSeenTimestamp = timestamp;
    }

    public int TotalLength { get; }

    public int FragmentCount { get; }

    public int ReceivedFragmentCount { get; private set; }

    public int ReceivedByteCount { get; private set; }

    public int MissingFragmentCount => FragmentCount - ReceivedFragmentCount;

    public byte[] TotalPayload { get; }

    public long LastSeenTimestamp { get; private set; }

    /// <summary>Complete only when every fragment is present and the accepted ranges
    /// form one gap-free, non-overlapping cover of the whole payload.</summary>
    public bool IsComplete
    {
        get
        {
            if (ReceivedFragmentCount != FragmentCount || ReceivedByteCount != TotalLength) return false;
            var expectedOffset = 0;
            for (var number = 0; number < FragmentCount; number++)
            {
                if (_fragmentOffsets[number] != expectedOffset) return false;
                expectedOffset += _fragmentLengths[number];
            }
            return expectedOffset == TotalLength;
        }
    }

    public bool IsCompatible(int totalLength, int fragmentCount)
    {
        return TotalLength == totalLength && FragmentCount == fragmentCount;
    }

    public bool TryAddFragment(int fragmentNumber, int fragmentOffset, ReadOnlySpan<byte> payload, long timestamp)
    {
        if (fragmentNumber < 0 || fragmentNumber >= FragmentCount || fragmentOffset < 0 || payload.Length <= 0)
        {
            return false;
        }

        if (fragmentOffset > TotalLength || payload.Length > TotalLength - fragmentOffset)
        {
            return false;
        }

        LastSeenTimestamp = timestamp;

        int existingOffset = _fragmentOffsets[fragmentNumber];
        if (existingOffset >= 0)
        {
            return existingOffset == fragmentOffset && _fragmentLengths[fragmentNumber] == payload.Length;
        }

        int fragmentEnd = fragmentOffset + payload.Length;
        // Check every accepted fragment, not just the immediate neighbours: a
        // non-adjacent duplicate or overlapping range must be rejected too.
        for (var number = 0; number < FragmentCount; number++)
        {
            if (number == fragmentNumber || _fragmentOffsets[number] < 0) continue;
            int otherEnd = _fragmentOffsets[number] + _fragmentLengths[number];
            if (fragmentOffset < otherEnd && fragmentEnd > _fragmentOffsets[number]) return false;
        }

        payload.CopyTo(TotalPayload.AsSpan(fragmentOffset, payload.Length));
        _fragmentOffsets[fragmentNumber] = fragmentOffset;
        _fragmentLengths[fragmentNumber] = payload.Length;
        ReceivedFragmentCount++;
        ReceivedByteCount += payload.Length;
        return true;
    }
}