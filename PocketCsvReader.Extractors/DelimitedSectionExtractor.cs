namespace PocketCsvReader.Extractors;

/// <summary>Exposes the first section framed by two byte sequences.</summary>
/// <remarks>
/// Works on seekable and forward-only sources. The scan limit includes both markers and leading bytes.
/// A forward-only source buffers the selected section within that limit.
/// </remarks>
public sealed class DelimitedSectionExtractor : IExtractor
{
    private readonly byte[] _startMarker;
    private readonly byte[] _endMarker;
    private readonly int[] _startFallback;
    private readonly int[] _endFallback;
    private readonly bool _includeStart;
    private readonly bool _includeEnd;
    private readonly int _maxScanBytes;

    public DelimitedSectionExtractor(ReadOnlySpan<byte> startMarker, ReadOnlySpan<byte> endMarker,
        bool includeStart = false, bool includeEnd = false, int maxScanBytes = 1024 * 1024)
    {
        if (startMarker.IsEmpty) throw new ArgumentException("The start marker cannot be empty.", nameof(startMarker));
        if (endMarker.IsEmpty) throw new ArgumentException("The end marker cannot be empty.", nameof(endMarker));
        if (maxScanBytes < (long)startMarker.Length + endMarker.Length)
            throw new ArgumentOutOfRangeException(nameof(maxScanBytes), "The scan limit must allow both markers.");
        (_startMarker, _endMarker) = (startMarker.ToArray(), endMarker.ToArray());
        (_startFallback, _endFallback) = (BuildFallback(_startMarker), BuildFallback(_endMarker));
        (_includeStart, _includeEnd, _maxScanBytes) = (includeStart, includeEnd, maxScanBytes);
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        int budget = _maxScanBytes;
        Find(source, _startMarker, _startFallback, ref budget);
        if (source.CanSeek)
        {
            long start = source.Position - (_includeStart ? _startMarker.Length : 0);
            Find(source, _endMarker, _endFallback, ref budget);
            long end = source.Position - (_includeEnd ? 0 : _endMarker.Length);
            source.Position = start;
            return new PayloadStream(source, end - start);
        }

        using var buffered = new MemoryStream();
        if (_includeStart) buffered.Write(_startMarker);
        Find(source, _endMarker, _endFallback, ref budget, buffered);
        int length = (int)buffered.Length - (_includeEnd ? 0 : _endMarker.Length);
        return new MemoryStream(buffered.GetBuffer(), 0, length, writable: false);
    }

    private static void Find(Stream source, byte[] marker, int[] fallback, ref int budget, MemoryStream? output = null)
    {
        Span<byte> next = stackalloc byte[1];
        int matched = 0;
        while (budget > 0 && source.Read(next) != 0)
        {
            budget--;
            output?.WriteByte(next[0]);
            matched = Advance(marker, fallback, matched, next[0]);
            if (matched == marker.Length) return;
        }
        throw new InvalidDataException("A section marker was not found within the scan limit.");
    }

    private static int[] BuildFallback(byte[] marker)
    {
        var fallback = new int[marker.Length];
        for (int i = 1; i < marker.Length; i++)
            fallback[i] = Advance(marker, fallback, fallback[i - 1], marker[i]);
        return fallback;
    }

    private static int Advance(byte[] marker, int[] fallback, int matched, byte value)
    {
        while (matched > 0 && marker[matched] != value)
            matched = fallback[matched - 1];
        return marker[matched] == value ? matched + 1 : matched;
    }
}
