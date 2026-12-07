using System.Buffers.Binary;

namespace PocketCsvReader.Extractors;

/// <summary>Exposes a top-level chunk's raw payload from a little-endian RIFF form.</summary>
/// <remarks>Supports seekable and forward-only input. Occurrences are one-based. RF64 and RIFX are unsupported.</remarks>
public sealed class RiffChunkExtractor : IExtractor
{
    private readonly uint _chunkType;
    private readonly int _occurrence;

    public RiffChunkExtractor(string chunkType, int occurrence = 1)
    {
        _chunkType = ExtractionInput.FourCc(chunkType, nameof(chunkType));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        _occurrence = occurrence;
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        Span<byte> header = stackalloc byte[8];
        ExtractionInput.ReadExactly(source, header);
        if (!header[..4].SequenceEqual("RIFF"u8))
            throw new InvalidDataException("Expected a little-endian RIFF form.");
        long remaining = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        ExtractionInput.RequireAvailable(source, remaining);
        if (remaining < 4)
            throw new InvalidDataException("The RIFF form type is missing.");
        ExtractionInput.ReadExactly(source, header[..4]);
        remaining -= 4;

        int matches = _occurrence;
        while (remaining > 0)
        {
            if (remaining < header.Length)
                throw new InvalidDataException("A RIFF chunk header crosses the form boundary.");
            ExtractionInput.ReadExactly(source, header);
            long length = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long padded = length + (length & 1);
            remaining -= header.Length;
            if (padded > remaining)
                throw new InvalidDataException("A RIFF chunk crosses the form boundary.");
            if (ExtractionInput.BigEndianCode(header) == _chunkType && --matches == 0)
                return new PayloadStream(source, length);
            ExtractionInput.Skip(source, padded);
            remaining -= padded;
        }
        throw new InvalidDataException("The requested RIFF chunk was not found.");
    }
}
