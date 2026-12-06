using System.Collections;
using System.Formats.Tar;
using System.IO.Compression;

namespace PocketCsvReader;

public static partial class From
{
    /// <summary>Returns sequential CSV stream factories for matching regular files in a local ZIP, TAR, or .tar.gz archive.</summary>
    /// <param name="archive">The archive path. The file extension identifies the format.</param>
    /// <param name="pattern">A case-sensitive, archive-root-relative glob with the same syntax as <see cref="Glob"/>.</param>
    /// <returns>One stream factory per matching entry, in archive order. No matches yield an empty sequence.</returns>
    /// <remarks>
    /// Pass the sequence directly to the CSV batch reader to consume it sequentially, even with parallel files
    /// configured. When enumerating manually, invoke each factory once and finish reading and dispose its stream
    /// before advancing. Dispose the enumeration to close the archive when stopping early.
    /// </remarks>
    public static IEnumerable<Func<Stream>> Archive(string archive, string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archive);
        var glob = new PathGlob(pattern);
        var path = Path.GetFullPath(archive);

        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return new ArchiveFactories(ReadZip(path, glob));
        if (path.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
            return new ArchiveFactories(ReadTar(path, glob, gzip: false));
        if (path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            return new ArchiveFactories(ReadTar(path, glob, gzip: true));
        throw new ArgumentException("Expected a .zip, .tar, or .tar.gz archive.", nameof(archive));
    }

    private static IEnumerable<Func<Stream>> ReadZip(string path, PathGlob glob)
    {
        using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in zip.Entries)
        {
            // ZIP can store Unix file type bits in the high word or DOS attributes in the low word.
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            const int dosDirectoryOrVolumeLabel = 0x18;
            if (unixType is not (0 or 0x8000) || (entry.ExternalAttributes & dosDirectoryOrVolumeLabel) != 0
                || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;

            if (MatchesEntry(glob, entry.FullName))
                yield return entry.Open;
        }
    }

    private static IEnumerable<Func<Stream>> ReadTar(string path, PathGlob glob, bool gzip)
    {
        using var file = File.OpenRead(path);
        using var compressed = gzip ? new GZipStream(file, CompressionMode.Decompress, leaveOpen: true) : null;
        using var tar = new TarReader((Stream?)compressed ?? file);
        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            var data = entry.DataStream;
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && MatchesEntry(glob, entry.Name))
                yield return () => new TarEntryStream(data ?? Stream.Null);

            // A forward-only TAR must consume unread payload bytes before the next header.
            // Drain only on advancement and leave the underlying entry stream open for TarReader.
            if (gzip && data is not null && data.Position < entry.Length)
                data.CopyTo(Stream.Null, bufferSize: 8192);
        }
    }

    private static bool MatchesEntry(PathGlob glob, string name)
    {
        if (name.StartsWith("./", StringComparison.Ordinal))
            name = name[2..];
        return glob.Matches(name);
    }

    internal sealed class ArchiveFactories(IEnumerable<Func<Stream>> entries) : IEnumerable<Func<Stream>>
    {
        public IEnumerator<Func<Stream>> GetEnumerator()
        {
            foreach (var open in entries)
            {
                Func<Stream>? active = open;
                Stream? stream = null;
                try
                {
                    yield return () =>
                    {
                        var factory = active ?? throw new InvalidOperationException("The archive entry factory is no longer active.");
                        active = null;
                        return stream = factory();
                    };
                }
                finally
                {
                    active = null;
                    stream?.Dispose();
                }
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // TarReader owns the substream and needs it alive when it advances a forward-only archive.
    private sealed class TarEntryStream(Stream data) : Stream
    {
        private Stream? _data = data;

        private Stream Data => _data ?? throw new ObjectDisposedException(nameof(TarEntryStream));

        public override bool CanRead => _data?.CanRead == true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Data.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => Data.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Data.ReadAsync(buffer, cancellationToken);

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _data = null;
            base.Dispose(disposing);
        }
    }
}
