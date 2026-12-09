using System.Buffers.Binary;
using System.Text;

namespace PocketCsvReader.Media.Testing;

internal static class ExifFixture
{
    internal const int UnnamedTag = 0xC700;
    internal const int BinaryTag = 0xC701;

    // Minimal little-endian TIFF metadata inside a JPEG APP1 segment.
    internal static byte[] Jpeg(string camera, int orientation = 6)
    {
        byte[] cameraBytes = Encoding.ASCII.GetBytes(camera + "\0");
        byte[] dateBytes = "2026:12:07 09:08:07\0"u8.ToArray();
        byte[] binaryTag = [10, 20, 30, 40, 50, 60];

        const int firstIfd = 8;
        const int subIfd = firstIfd + 2 + (5 * 12) + 4;
        const int cameraOffset = subIfd + 2 + (2 * 12) + 4;
        int dateOffset = cameraOffset + cameraBytes.Length;
        int binaryOffset = dateOffset + dateBytes.Length;

        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write("II"u8);
        writer.Write((ushort)42);
        writer.Write(firstIfd);
        writer.Write((ushort)5);
        Tag(writer, 0x0110, 2, cameraBytes.Length, cameraOffset);
        Tag(writer, 0x0112, 3, 1, orientation);
        Tag(writer, 0x8769, 4, 1, subIfd);
        Tag(writer, UnnamedTag, 4, 1, 21);
        Tag(writer, BinaryTag, 7, binaryTag.Length, binaryOffset);
        writer.Write(0);
        writer.Write((ushort)2);
        Tag(writer, 0x9003, 2, dateBytes.Length, dateOffset);
        Tag(writer, UnnamedTag, 4, 1, 42);
        writer.Write(0);
        writer.Write(cameraBytes);
        writer.Write(dateBytes);
        writer.Write(binaryTag);
        return Frame(buffer.ToArray());
    }

    private static void Tag(BinaryWriter writer, ushort id, ushort type, int count, int value)
    {
        writer.Write(id);
        writer.Write(type);
        writer.Write(count);
        writer.Write(value);
    }

    internal static byte[] Frame(byte[] tiff)
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE1, 0, 0, .. "Exif\0\0"u8, .. tiff, 0xFF, 0xD9];
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(4, 2), checked((ushort)(tiff.Length + 8)));
        return jpeg;
    }
}
