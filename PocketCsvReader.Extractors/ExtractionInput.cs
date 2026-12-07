using System.Buffers;
using System.Buffers.Binary;

namespace PocketCsvReader.Extractors;

internal static class ExtractionInput
{
    internal static void Validate(Stream source, bool seekable = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead) throw new ArgumentException("The source must be readable.", nameof(source));
        if (seekable && !source.CanSeek) throw new NotSupportedException("This extractor requires a seekable source.");
    }

    internal static void RequireAvailable(Stream source, long length)
    {
        if (length < 0 || (source.CanSeek && length > source.Length - source.Position))
            throw new InvalidDataException("The declared range exceeds the available input.");
    }

    internal static void ReadExactly(Stream source, Span<byte> bytes)
    {
        try { source.ReadExactly(bytes); }
        catch (EndOfStreamException exception) { throw new InvalidDataException("The container header is truncated.", exception); }
    }

    internal static int ReadByte(Stream source)
    {
        Span<byte> value = stackalloc byte[1];
        ReadExactly(source, value);
        return value[0];
    }

    internal static void Skip(Stream source, long length)
    {
        RequireAvailable(source, length);
        if (length == 0) return;
        if (source.CanSeek)
        {
            source.Seek(length, SeekOrigin.Current);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(8192, length));
        try
        {
            while (length > 0)
            {
                int count = (int)Math.Min(buffer.Length, length);
                ReadExactly(source, buffer.AsSpan(0, count));
                length -= count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static uint FourCc(string code, string parameter)
    {
        ArgumentNullException.ThrowIfNull(code, parameter);
        if (code.Length != 4 || code.Any(c => c is < ' ' or > '~'))
            throw new ArgumentException("A FourCC must contain exactly four printable ASCII bytes.", parameter);
        return ((uint)code[0] << 24) | ((uint)code[1] << 16) | ((uint)code[2] << 8) | code[3];
    }

    internal static uint BigEndianCode(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32BigEndian(bytes);
}
