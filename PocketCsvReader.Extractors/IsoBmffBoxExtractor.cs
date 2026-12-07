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
        while (remaining != 0 && ReadHeader(source, remaining) is { } box)
        {
            remaining -= box.Size;
            if (box.Type != _path[depth])
            {
                ExtractionInput.Skip(source, box.PayloadSize);
            }
            else if (depth + 1 < _path.Length)
            {
                if (Find(source, box.PayloadSize, depth + 1, ref matches) is { } match)
                    return match;
            }
            else
            {
                if (--matches == 0)
                    return new PayloadStream(source, box.PayloadSize);
                ExtractionInput.Skip(source, box.PayloadSize);
            }
        }
        return null;
    }

    private static BoxHeader? ReadHeader(Stream source, long? remaining)
    {
        Span<byte> header = stackalloc byte[8];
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

        int userTypeSize = type == Uuid ? 16 : 0;
        headerSize += userTypeSize;
        if (size < (uint)headerSize || size > (ulong)(remaining ?? long.MaxValue))
            throw new InvalidDataException("The ISO BMFF box size exceeds its container boundary or is smaller than its header.");
        ExtractionInput.Skip(source, userTypeSize);
        return new BoxHeader(type, (long)size, (long)size - headerSize);
    }

    private readonly record struct BoxHeader(uint Type, long Size, long PayloadSize);
}
