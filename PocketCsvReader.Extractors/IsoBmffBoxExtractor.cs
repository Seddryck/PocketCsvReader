using System.Buffers.Binary;

namespace PocketCsvReader.Extractors;

/// <summary>Exposes an ISO BMFF box payload by top-level type or slash-delimited box path.</summary>
/// <remarks>
/// Paths traverse containers whose payload begins directly with child boxes. Occurrences are one-based across
/// all matching paths. A size-to-end box requires a known enclosing boundary or a seekable input.
/// </remarks>
public sealed class IsoBmffBoxExtractor : IExtractor
{
    private const uint Uuid = 0x75756964;
    private readonly uint[] _path;
    private readonly int _occurrence;

    public IsoBmffBoxExtractor(string boxPath, int occurrence = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(boxPath);
        var parts = boxPath.Split('/');
        if (parts.Length > 32)
            throw new ArgumentException("The box path can contain at most 32 components.", nameof(boxPath));
        _path = Array.ConvertAll(parts, part => ExtractionInput.FourCc(part, nameof(boxPath)));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        _occurrence = occurrence;
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        int matches = _occurrence;
        long? length = source.CanSeek ? source.Length - source.Position : null;
        return Find(source, length, 0, ref matches)
            ?? throw new InvalidDataException("The requested ISO BMFF box was not found.");
    }

    private Stream? Find(Stream source, long? remaining, int depth, ref int matches)
    {
        Span<byte> header = stackalloc byte[8];
        while (remaining != 0)
        {
            if (remaining < header.Length)
                throw new InvalidDataException("An ISO BMFF box header crosses its parent boundary.");
            if (source.Read(header[..1]) == 0)
            {
                if (remaining is null) return null;
                throw new InvalidDataException("The ISO BMFF container is truncated.");
            }
            ExtractionInput.ReadExactly(source, header[1..]);
            uint type = ExtractionInput.BigEndianCode(header[4..]);
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header);
            int headerSize = 8;
            if (size == 1)
            {
                headerSize += 8;
                if (remaining < headerSize)
                    throw new InvalidDataException("An extended ISO BMFF header crosses its parent boundary.");
                ExtractionInput.ReadExactly(source, header);
                size = BinaryPrimitives.ReadUInt64BigEndian(header);
            }
            else if (size == 0)
            {
                size = (ulong)(remaining ?? throw new NotSupportedException(
                    "A size-to-end ISO BMFF box requires a known enclosing boundary."));
            }

            if (type == Uuid) headerSize += 16;
            if (size > long.MaxValue || size < (uint)headerSize || (long)size > remaining)
                throw new InvalidDataException("The ISO BMFF box size exceeds its container boundary or is smaller than its header.");
            if (type == Uuid) ExtractionInput.Skip(source, 16);

            long payloadSize = (long)size - headerSize;
            if (type == _path[depth])
            {
                if (depth + 1 < _path.Length)
                {
                    if (Find(source, payloadSize, depth + 1, ref matches) is { } result)
                        return result;
                    remaining -= (long)size;
                    continue;
                }
                if (--matches == 0) return new PayloadStream(source, payloadSize);
            }
            ExtractionInput.Skip(source, payloadSize);
            remaining -= (long)size;
        }
        return null;
    }
}
