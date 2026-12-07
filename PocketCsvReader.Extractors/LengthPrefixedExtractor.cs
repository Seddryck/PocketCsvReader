using System.Buffers.Binary;

namespace PocketCsvReader.Extractors;

/// <summary>Exposes the payload immediately after an unsigned length prefix.</summary>
/// <remarks>Supports seekable and forward-only sources. The prefix offset is relative to the source origin.</remarks>
public sealed class LengthPrefixedExtractor : IExtractor
{
    private readonly int _prefixSize;
    private readonly bool _littleEndian;
    private readonly long _prefixOffset;
    private readonly long _maxPayloadSize;

    public LengthPrefixedExtractor(int prefixSize, bool littleEndian = true, long prefixOffset = 0,
        long maxPayloadSize = long.MaxValue)
    {
        if (prefixSize is not (1 or 2 or 4 or 8))
            throw new ArgumentOutOfRangeException(nameof(prefixSize), "The length prefix must be 1, 2, 4 or 8 bytes.");
        ArgumentOutOfRangeException.ThrowIfNegative(prefixOffset);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPayloadSize);
        if (prefixOffset > long.MaxValue - prefixSize)
            throw new ArgumentOutOfRangeException(nameof(prefixOffset), "The prefix exceeds the supported offset.");
        (_prefixSize, _littleEndian, _prefixOffset, _maxPayloadSize) = (prefixSize, littleEndian, prefixOffset, maxPayloadSize);
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        ExtractionInput.Skip(source, _prefixOffset);
        Span<byte> encoded = stackalloc byte[8];
        encoded.Clear();
        ExtractionInput.ReadExactly(source, _littleEndian ? encoded[.._prefixSize] : encoded[^_prefixSize..]);
        ulong length = _littleEndian
            ? BinaryPrimitives.ReadUInt64LittleEndian(encoded)
            : BinaryPrimitives.ReadUInt64BigEndian(encoded);
        if (length > (ulong)_maxPayloadSize || length > (ulong)(long.MaxValue - _prefixOffset - _prefixSize))
            throw new InvalidDataException("The declared payload exceeds the configured or supported size.");
        return new PayloadStream(source, (long)length);
    }
}
