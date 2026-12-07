using System.Buffers.Binary;

namespace PocketCsvReader.Extractors;

/// <summary>Exposes raw PNG chunk data, excluding the framing and CRC.</summary>
/// <remarks>Supports seekable and forward-only input. Occurrences are one-based. CRC values are not verified.</remarks>
public sealed class PngChunkExtractor : IExtractor
{
    private const uint EndChunk = 0x49454E44; // IEND
    private readonly uint _chunkType;
    private readonly int _occurrence;

    public PngChunkExtractor(string chunkType, int occurrence = 1)
    {
        _chunkType = ExtractionInput.FourCc(chunkType, nameof(chunkType));
        if (chunkType.Any(c => c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))) || char.IsLower(chunkType[2]))
            throw new ArgumentException("A PNG chunk type requires ASCII letters and an uppercase third letter.", nameof(chunkType));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        _occurrence = occurrence;
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        Span<byte> header = stackalloc byte[8];
        ExtractionInput.ReadExactly(source, header);
        if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504E470D0A1A0A)
            throw new InvalidDataException("The PNG signature is invalid.");

        int remaining = _occurrence;
        while (true)
        {
            ExtractionInput.ReadExactly(source, header);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header);
            uint type = ExtractionInput.BigEndianCode(header[4..]);
            if (length > int.MaxValue || (type == EndChunk && length != 0))
                throw new InvalidDataException("The PNG chunk length is invalid.");
            ExtractionInput.RequireAvailable(source, (long)length + 4);
            if (type == _chunkType && --remaining == 0)
                return new PayloadStream(source, length);
            ExtractionInput.Skip(source, (long)length + 4);
            if (type == EndChunk)
                throw new InvalidDataException("The requested PNG chunk was not found before IEND.");
        }
    }
}
