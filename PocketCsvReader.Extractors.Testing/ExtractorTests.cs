using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using NUnit.Framework;

namespace PocketCsvReader.Extractors.Testing;

public class ExtractorTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task FixedRangeStartsAtCurrentOriginAndKeepsSourceOpen(bool seekable)
    {
        using Stream source = Input("!xxpayloadafter"u8.ToArray(), seekable);
        Assert.That(source.ReadByte(), Is.EqualTo((int)'!'));
        using (var payload = new FixedRangeExtractor(2, 7).Extract(source))
        {
            Assert.That(await ReadAsync(payload), Is.EqualTo("payload"u8.ToArray()));
            Assert.That(payload.ReadByte(), Is.EqualTo(-1));
            if (seekable)
            {
                Assert.That(payload.Seek(-1, SeekOrigin.End), Is.EqualTo(6));
                Assert.That(payload.ReadByte(), Is.EqualTo((int)'d'));
                Assert.Throws<IOException>(() => payload.Seek(1, SeekOrigin.End));
            }
        }
        Assert.That(source.ReadByte(), Is.EqualTo((int)'a'));
    }

    [Test]
    public void FixedRangeRejectsOverflowAndTruncation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FixedRangeExtractor(long.MaxValue, 1));
        Assert.Throws<InvalidDataException>(() => new FixedRangeExtractor(2, 0).Extract(Input([1], true)));

        using var forward = Input([1], false);
        using var payload = new FixedRangeExtractor(0, 2).Extract(forward);
        Assert.That(payload.ReadByte(), Is.EqualTo(1));
        Assert.Throws<InvalidDataException>(() => payload.ReadByte());
    }

    [TestCase(1, true)]
    [TestCase(2, false)]
    [TestCase(4, true)]
    [TestCase(8, false)]
    public void ReadsUnsignedLengthAndPrefixOffset(int width, bool littleEndian)
    {
        byte[] binary = [9, .. new byte[width], 1, 2, 3, 99];
        binary[littleEndian ? 1 : width] = 3;
        using var source = Input(binary, false);
        using var payload = new LengthPrefixedExtractor(width, littleEndian, prefixOffset: 1).Extract(source);
        Assert.That(Read(payload), Is.EqualTo(new byte[] { 1, 2, 3 }));
        Assert.That(source.ReadByte(), Is.EqualTo(99));
    }

    [Test]
    public void LengthPrefixRejectsTruncationAndOversizedUnsignedValues()
    {
        AssertInvalid(new LengthPrefixedExtractor(4), [1, 0, 0]);
        AssertInvalid(new LengthPrefixedExtractor(8), [0, 0, 0, 0, 0, 0, 0, 128]);
        AssertInvalid(new LengthPrefixedExtractor(1, maxPayloadSize: 1), [2, 0, 0]);
        AssertInvalid(new LengthPrefixedExtractor(1), [2, 0]);
    }

    [Test]
    public void FooterExcludesTrailingBytesAndCannotCrossOrigin()
    {
        using var source = Input("outsidefoot!"u8.ToArray(), true);
        source.Position = 7;
        using var payload = new FooterExtractor(4, 1).Extract(source);
        Assert.That(Read(payload), Is.EqualTo("foot"u8.ToArray()));
        source.Position = 8;
        Assert.Throws<InvalidDataException>(() => new FooterExtractor(4, 1).Extract(source));
        using var forward = Input([1], false);
        Assert.Throws<NotSupportedException>(() => new FooterExtractor(1).Extract(forward));
    }

    [TestCase(true, true, true, "ababdataaab")]
    [TestCase(false, false, false, "data")]
    [TestCase(false, true, false, "ababdata")]
    [TestCase(true, false, true, "dataaab")]
    public void DelimitersHandleOverlapAndExplicitInclusion(bool seekable, bool includeStart, bool includeEnd, string expected)
    {
        using var source = Input("aababdataaab!"u8.ToArray(), seekable);
        using var payload = new DelimitedSectionExtractor("abab"u8, "aab"u8, includeStart, includeEnd).Extract(source);
        Assert.That(Read(payload), Is.EqualTo(System.Text.Encoding.ASCII.GetBytes(expected)));
        if (!seekable) Assert.That(source.ReadByte(), Is.EqualTo((int)'!'));
    }

    [Test]
    public void DelimitersFailWhenEitherMarkerIsMissingOrBeyondTheLimit()
    {
        var extractor = new DelimitedSectionExtractor("["u8, "]"u8, maxScanBytes: 4);
        AssertInvalid(extractor, "abc]"u8.ToArray());
        AssertInvalid(extractor, "[abc"u8.ToArray());
        AssertInvalid(extractor, "[abc]"u8.ToArray());
    }

    [Test]
    public void ZipUsesExactPathsAtTheCurrentOriginAndLeavesSourceOpen()
    {
        using var source = Input([0, 1, .. Zip(("one.csv", [1]), ("path/one.csv", [2, 3]))], true);
        source.Position = 2;
        using (var payload = new ZipEntryExtractor("path/one.csv", maxPayloadSize: 2).Extract(source))
            Assert.That(Read(payload), Is.EqualTo(new byte[] { 2, 3 }));
        Assert.That(source.CanRead, Is.True);
        AssertInvalid(new ZipEntryExtractor("ONE.csv"), Zip(("one.csv", [1])));
        AssertInvalid(new ZipEntryExtractor("one.csv", 0), Zip(("one.csv", [1])));
        AssertInvalid(new ZipEntryExtractor("one.csv"), Zip(("one.csv", [1]), ("one.csv", [2])));
        AssertInvalid(new ZipEntryExtractor("one.csv"), [0x50, 0x4B, 0, 0]);
        using var forward = Input(Zip(("one.csv", [1])), false);
        Assert.Throws<NotSupportedException>(() => new ZipEntryExtractor("one.csv").Extract(forward));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TarMatchesRegularEntriesAndRejectsSeekableDuplicates(bool seekable)
    {
        var extractor = new TarEntryExtractor("dir/data", maxPayloadSize: 3);
        byte[] archive = Tar(("dir/", null), ("dir/data", [4, 5, 6]), ("later", [7]));
        using var source = Input([99, .. archive], seekable);
        source.ReadByte();
        using (var payload = extractor.Extract(source))
            Assert.That(Read(payload), Is.EqualTo(new byte[] { 4, 5, 6 }));
        Assert.That(source.CanRead, Is.True);

        byte[] duplicate = Tar(("dir/data", [1]), ("dir/data", [2]));
        using var duplicates = Input(duplicate, seekable);
        if (seekable)
        {
            Assert.Throws<InvalidDataException>(() => extractor.Extract(duplicates));
        }
        else
        {
            using var first = extractor.Extract(duplicates);
            Assert.That(Read(first), Is.EqualTo(new byte[] { 1 }));
        }
        AssertInvalid(extractor, archive[..200]);
        AssertInvalid(extractor, Tar(("dir/data", [1, 2, 3, 4])));
        AssertInvalid(new TarEntryExtractor("dir/"), archive);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void JpegMatchesIdentifierAndExposesRawExifBeforeSos(bool seekable)
    {
        byte[] bytes = [0xFF, 0xD8,
            .. Segment("http"u8, [99]),
            .. Segment("Exif\0\0"u8, [1]),
            .. Segment("Exif\0\0"u8, [0x49, 0x49, 0x2A, 0x00]),
            0xFF, 0xDA, .. Segment("Exif\0\0"u8, [7])];
        using var jpeg = Input(bytes, seekable);
        using (var exif = new JpegSegmentExtractor(0xE1, "Exif\0\0"u8, 2, stripIdentifier: true).Extract(jpeg))
            Assert.That(Read(exif), Is.EqualTo(new byte[] { 0x49, 0x49, 0x2A, 0 }));
        Assert.That(jpeg.ReadByte(), Is.EqualTo(0xFF));
        AssertInvalid(new JpegSegmentExtractor(0xE1, "Exif\0\0"u8, 3), bytes);
        AssertInvalid(new JpegSegmentExtractor(0xE1), [0xFF, 0xD8, 0xFF, 0xE1, 0, 1]);

        using var withId = Input(bytes, seekable);
        using var unstripped = new JpegSegmentExtractor(0xE1, "Exif\0\0"u8).Extract(withId);
        Assert.That(Read(unstripped), Is.EqualTo(new byte[] { 69, 120, 105, 102, 0, 0, 1 }));
    }

    [Test]
    public void PngSelectsRawChunkDataExcludingCrc()
    {
        byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
        byte[] bytes = [.. signature, .. PngChunk("tEXt"u8, [1]), .. PngChunk("tEXt"u8, [2, 3]),
            .. PngChunk("IEND"u8, []), .. PngChunk("eXIf"u8, [7])];
        using var source = Input(bytes, false);
        using var payload = new PngChunkExtractor("tEXt", 2).Extract(source);
        Assert.That(Read(payload), Is.EqualTo(new byte[] { 2, 3 }));
        Assert.That(source.ReadByte(), Is.EqualTo(0));
        AssertInvalid(new PngChunkExtractor("eXIf"), bytes);
        AssertInvalid(new PngChunkExtractor("tEXt"), [.. signature, 0x80, 0, 0, 0, .. "tEXt"u8]);
        AssertInvalid(new PngChunkExtractor("tEXt"), [.. signature, .. PngChunk("tEXt"u8, [1])[..^1]]);
    }

    [Test]
    public void RiffHonorsWordAlignmentAndContainerEnd()
    {
        byte[] bytes = [.. "RIFF"u8, 26, 0, 0, 0, .. "WEBP"u8,
            .. "JUNK"u8, 1, 0, 0, 0, 8, 0,
            .. "EXIF"u8, 3, 0, 0, 0, 1, 2, 3, 0,
            .. "EXIF"u8, 0, 0, 0, 0];
        using var source = Input(bytes, false);
        using var payload = new RiffChunkExtractor("EXIF").Extract(source);
        Assert.That(Read(payload), Is.EqualTo(new byte[] { 1, 2, 3 }));
        AssertInvalid(new RiffChunkExtractor("EXIF", 2), bytes);
        bytes[4]--;
        AssertInvalid(new RiffChunkExtractor("EXIF"), bytes);
    }

    [Test]
    public void IsoBmffTraversesPathsAndExtendedSizesAcrossRepeatedParents()
    {
        byte[] bytes = [.. Box("moov"u8, Box("uuid"u8, [.. new byte[16], 4])),
            .. Box("moov"u8, Box("uuid"u8, [.. new byte[16], 7, 8], extended: true))];
        using var source = Input(bytes, false);
        using var payload = new IsoBmffBoxExtractor("moov/uuid", 2).Extract(source);
        Assert.That(Read(payload), Is.EqualTo(new byte[] { 7, 8 }));
        AssertInvalid(new IsoBmffBoxExtractor("moov/data"), Box("moov"u8, [0, 0, 0, 12, .. "data"u8]));
        AssertInvalid(new IsoBmffBoxExtractor("uuid"), Box("uuid"u8, [0, 0]));
        AssertInvalid(new IsoBmffBoxExtractor("data"), [0, 0, 0, 1, .. "data"u8, 128, 0, 0, 0, 0, 0, 0, 0]);
    }

    [Test]
    public void IsoBmffSizeToEndUsesTheEnclosingBoundary()
    {
        byte[] openBox = [0, 0, 0, 0, .. "data"u8, 1, 2];
        using var seekable = Input(openBox, true);
        using var nested = Input(Box("moov"u8, openBox), false);
        using var forward = Input(openBox, false);
        using var topLevel = new IsoBmffBoxExtractor("data").Extract(seekable);
        using var child = new IsoBmffBoxExtractor("moov/data").Extract(nested);
        Assert.That(Read(topLevel), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.That(Read(child), Is.EqualTo(new byte[] { 1, 2 }));
        Assert.Throws<NotSupportedException>(() => new IsoBmffBoxExtractor("data").Extract(forward));
    }

    internal static Stream Input(byte[] bytes, bool seekable) => seekable ? new MemoryStream(bytes) : new ShortReadStream(bytes);

    internal static byte[] Read(Stream payload)
    {
        using var output = new MemoryStream();
        payload.CopyTo(output);
        return output.ToArray();
    }

    private static async Task<byte[]> ReadAsync(Stream payload)
    {
        using var output = new MemoryStream();
        await payload.CopyToAsync(output);
        return output.ToArray();
    }

    private static void AssertInvalid(IExtractor extractor, byte[] bytes)
    {
        using var source = Input(bytes, true);
        Assert.Throws<InvalidDataException>(() => extractor.Extract(source));
        Assert.That(source.CanRead, Is.True);
    }

    internal static byte[] Zip(params (string Path, byte[] Data)[] entries)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, data) in entries)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(data);
            }
        }
        return bytes.ToArray();
    }

    internal static byte[] Tar(params (string Path, byte[]? Data)[] entries)
    {
        using var bytes = new MemoryStream();
        using (var archive = new TarWriter(bytes, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (path, data) in entries)
            {
                using var entryData = data is null ? null : new MemoryStream(data);
                var entry = new PaxTarEntry(data is null ? TarEntryType.Directory : TarEntryType.RegularFile, path);
                if (entryData is not null) entry.DataStream = entryData;
                archive.WriteEntry(entry);
            }
        }
        return bytes.ToArray();
    }

    private static byte[] Segment(ReadOnlySpan<byte> prefix, byte[] data)
        => [0xFF, 0xE1, 0, (byte)(2 + prefix.Length + data.Length), .. prefix, .. data];

    private static byte[] PngChunk(ReadOnlySpan<byte> type, byte[] data)
        => [0, 0, 0, (byte)data.Length, .. type, .. data, 0, 0, 0, 0];

    private static byte[] Box(ReadOnlySpan<byte> type, byte[] data, bool extended = false)
    {
        int header = extended ? 16 : 8;
        byte[] box = new byte[header + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(box, extended ? 1 : box.Length);
        type.CopyTo(box.AsSpan(4, 4));
        if (extended) BinaryPrimitives.WriteInt64BigEndian(box.AsSpan(8, 8), box.Length);
        data.CopyTo(box, header);
        return box;
    }

    private sealed class ShortReadStream(byte[] content) : Stream
    {
        private readonly MemoryStream _source = new(content);
        public override bool CanRead => _source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => _source.Read(buffer, offset, Math.Min(count, 1));
        public override int Read(Span<byte> buffer) => _source.Read(buffer[..Math.Min(buffer.Length, 1)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _source.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing) _source.Dispose();
            base.Dispose(disposing);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
