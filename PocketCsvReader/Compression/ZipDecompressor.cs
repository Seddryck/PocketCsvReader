using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PocketCsvReader.Compression;
public class ZipDecompressor : IDecompressor
{
    private readonly Func<Stream, Stream> _decompressionStrategy;

    public ZipDecompressor(Func<Stream, Stream> decompressionStrategy)
    {
        _decompressionStrategy = decompressionStrategy ?? throw new ArgumentNullException(nameof(decompressionStrategy));
    }

    public Stream Decompress(Stream compressedStream)
    {
        return _decompressionStrategy(compressedStream);
    }

    public static ZipDecompressor Streaming() =>
        new ZipDecompressor(StreamingStrategy);

    public static ZipDecompressor Buffered() =>
        new ZipDecompressor(BufferedStrategy);

    // Extraction preserves the current logical origin and never buffers a
    // forward-only ZIP archive. The legacy direct-compression path is unchanged.
    internal static Stream DecompressForExtraction(Stream source)
        => OpenEntry(source, archive => archive.Entries.Count > 0
            ? archive.Entries[0]
            : throw new InvalidDataException("ZIP archive is empty."));

    internal static Stream OpenEntry(Stream source, Func<ZipArchive, ZipArchiveEntry> select)
    {
        if (!source.CanSeek)
            throw new NotSupportedException("ZIP extraction requires a seekable source.");

        var window = new PayloadStream(source, source.Length - source.Position);
        ZipArchive? archive = null;
        Stream? data = null;
        try
        {
            archive = new ZipArchive(window, ZipArchiveMode.Read);
            var entry = select(archive);
            data = entry.Open();
            return new PayloadStream(data, entry.Length, ownsStream: true, owner: archive);
        }
        catch
        {
            try { data?.Dispose(); }
            finally
            {
                if (archive is null) window.Dispose();
                else archive.Dispose();
            }
            throw;
        }
    }

    private static Stream StreamingStrategy(Stream zipStream)
    {
        var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count == 0)
            throw new InvalidOperationException("ZIP archive is empty.");

        // Returns the stream for the first entry — caller is responsible for disposal.
        return archive.Entries[0].Open();
    }

    private static Stream BufferedStrategy(Stream zipStream)
    {
        var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count == 0)
            throw new InvalidOperationException("ZIP archive is empty.");

        var entryStream = archive.Entries[0].Open();
        var output = new MemoryStream();
        using (entryStream)
        {
            entryStream.CopyTo(output);
        }

        output.Seek(0, SeekOrigin.Begin);
        return output;
    }
}
