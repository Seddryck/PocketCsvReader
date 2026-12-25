using NUnit.Framework;
using PocketCsvReader.Arrow;
using PocketCsvReader.Extractors;
using PocketCsvReader.Media.Configuration;
using static PocketCsvReader.Media.Testing.ExifFixture;

namespace PocketCsvReader.Media.Testing;

public sealed class ExifReaderTests
{
    [Test]
    public async Task GenericMapping_RemainsAvailableOnBoundExifReader()
    {
        var exif = Builder().WithTag<string>(ExifTag.Model, "Camera")
            .From(ReaderSource.From(Jpeg("Pocket Camera"))).Build();
        Func<System.Data.Common.DbDataReader, string> map = row => row.GetString(0);
        Assert.That(exif.To(map).Single(), Is.EqualTo("Pocket Camera"));
        await using var rows = exif.ToAsync(map).GetAsyncEnumerator();
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current, Is.EqualTo("Pocket Camera"));
        Assert.That(await rows.MoveNextAsync(), Is.False);
    }

    [Test]
    public void RowReaderContract_ExifProducesSharedRowsAndArrow()
    {
        IRowReader exif = Builder().WithTag<string>(ExifTag.Model, "Camera")
            .WithTag<DateTime>(ExifTag.DateTimeOriginal, "CapturedAt")
            .From(ReaderSource.From(Jpeg("Pocket Camera"))).Build();

        Assert.That(exif.ToDictionaries().Single()["Camera"], Is.EqualTo("Pocket Camera"));
        using var table = exif.ToDataTable();
        Assert.That(table.Rows[0]["CapturedAt"], Is.EqualTo("12/07/2026 09:08:07"));

        using var batch = exif.ToArrowBatches().Single();
        Assert.That(((Apache.Arrow.StringArray)batch.Column(0)).GetString(0), Is.EqualTo("Pocket Camera"));
    }

    [Test]
    public async Task ReaderSourceTests_BoundExifReaderAwaitsAByteOpener()
    {
        using var image = new MemoryStream(Jpeg("Pocket Camera"));
        var source = ReaderSource.From(_ => ValueTask.FromResult<Stream>(image));
        var bound = Builder().WithTag<string>(ExifTag.Model, "Camera").From(source).Build();
        await using var rows = bound.ToDataReader();
        var error = Assert.Throws<ReaderSourceNotSupportedException>(() => rows.Read());
        Assert.That(error!.Reason, Is.EqualTo(ReaderSourceRejection.RequiresAsync));
        Assert.That(await rows.ReadAsync(), Is.True);
        Assert.That(rows["Camera"], Is.EqualTo("Pocket Camera"));
        Assert.That(image.CanRead, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void NamedAndNumericSelectorsExposeTheSameOrderedTypedValues(bool useNamedTags)
    {
        var builder = Builder();
        if (useNamedTags)
        {
            builder.WithTag<string>(ExifTag.Model, "Camera")
                .WithTag<DateTime>(ExifTag.DateTimeOriginal, "CapturedAt");
        }
        else
        {
            builder.WithTag<string>("IFD0", 0x0110, "Camera")
                .WithTag<DateTime>("Exif SubIFD", 0x9003, "CapturedAt");
        }

        using var rows = builder.Build().ToDbDataReader(ReaderSource.From([() => new MemoryStream(Jpeg("Pocket Camera"))]));
        Assert.That(rows.FieldCount, Is.EqualTo(2));
        Assert.That(rows.GetName(0), Is.EqualTo("Camera"));
        Assert.That(rows.GetOrdinal("capturedat"), Is.EqualTo(1));
        Assert.That(rows.GetFieldType(1), Is.EqualTo(typeof(DateTime)));
        Assert.Throws<InvalidOperationException>(() => rows.GetValue(0));
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows.GetString(0), Is.EqualTo("Pocket Camera"));
        Assert.That(rows.GetDateTime(1), Is.EqualTo(new DateTime(2026, 12, 7, 9, 8, 7)));
        Assert.That(rows.Read(), Is.False);
        Assert.Throws<InvalidOperationException>(() => rows.GetValue(0));
    }

    [Test]
    public void ResolvesUncatalogedTagsInTheirOwnDirectoriesAndExposesDiscoverableIdentifiers()
    {
        var reader = Builder().WithTag<int>("IFD0", UnnamedTag, "RootValue")
            .WithTag<uint>("Exif SubIFD", UnnamedTag, "NestedValue")
            .WithTag<byte[]>("IFD0", BinaryTag, "BinaryValue")
            .WithTag<object>("IFD0", BinaryTag, "RawValue")
            .WithTag<string>(ExifTag.LensModel, "Missing")
            .Build();

        using var image = new MemoryStream(Jpeg("Pocket Camera"));
        var tags = reader.ReadTags(image).Select(info => info.Tag).ToArray();
        Assert.That(image.CanRead, Is.True);
        Assert.That(tags, Does.Contain(new ExifTag("Exif IFD0", UnnamedTag)));
        Assert.That(tags, Does.Contain(new ExifTag("Exif SubIFD", UnnamedTag)));

        using var rows = reader.ToDataReader(ReaderSource.From([() => new MemoryStream(Jpeg("Pocket Camera"))]));
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows.GetInt32(0), Is.EqualTo(21));
        Assert.That(rows.GetValue(1), Is.TypeOf<uint>().And.EqualTo(42u));
        Assert.That(rows.GetValue(3), Is.EqualTo(new byte[] { 10, 20, 30, 40, 50, 60 }));
        Assert.That(rows.IsDBNull(4), Is.True);

        var bytes = new byte[3];
        Assert.That(rows.GetBytes(2, 1, bytes, 0, 3), Is.EqualTo(3));
        Assert.That(bytes, Is.EqualTo(new byte[] { 20, 30, 40 }));
        Assert.That(rows.GetBytes(2, 0, null, 0, 0), Is.EqualTo(6));
        var values = new object[2];
        Assert.That(rows.GetValues(values), Is.EqualTo(2));
        Assert.That(values, Is.EqualTo(new object[] { 21, 42u }));
    }

    [Test]
    public void GlobOpensImagesOnDemandAndPathsUseTheSameReader()
    {
        var directory = Directory.CreateTempSubdirectory("pocket-exif-");
        try
        {
            var a = Path.Combine(directory.FullName, "a.jpg");
            var b = Path.Combine(directory.FullName, "b.jpg");
            File.WriteAllBytes(a, Jpeg("Camera A"));
            File.WriteAllBytes(b, Jpeg("Camera B"));
            File.WriteAllBytes(Path.Combine(directory.FullName, "ignored.bin"), [0]);
            var media = Builder().WithTag<string>(ExifTag.Model, "Camera").Build();

            using var lockA = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.None);
            using var lockB = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.None);
            using (var rows = media.ToDbDataReader(ReaderSource.From(From.Glob(directory.FullName, "**/*.jpg"))))
            {
                lockA.Dispose();
                Assert.That(rows.Read(), Is.True);
                Assert.That(rows["Camera"], Is.EqualTo("Camera A"));
                using var reopened = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.None);
                lockB.Dispose();
                Assert.That(rows.Read(), Is.True);
                Assert.That(rows["Camera"], Is.EqualTo("Camera B"));
                Assert.That(rows.Read(), Is.False);
            }

            using var direct = media.ToDataReader(ReaderSource.Files(new[] { b }));
            Assert.That(direct.Read(), Is.True);
            Assert.That(direct["Camera"], Is.EqualTo("Camera B"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task AsyncReadClosesTheStreamBeforePublishingAndEarlyDisposalStopsEnumeration()
    {
        var events = new List<string>();
        IEnumerable<Func<Stream>> Sources()
        {
            try
            {
                yield return () =>
                {
                    events.Add("open image");
                    return new TrackedImage(events, "Camera A");
                };
                throw new AssertionException("Unexpected enumeration of the second image.");
            }
            finally { events.Add("close inputs"); }
        }

        var media = Builder().WithTag<string>(ExifTag.Model, "Camera").Build();
        await using (var reader = media.ToDataReader(ReaderSource.From(Sources())))
        {
            Assert.That(events, Is.Empty);
            Assert.That(await reader.ReadAsync(), Is.True);
            Assert.That(events, Is.EqualTo(new[] { "open image", "close image asynchronously" }));
            Assert.That(reader["Camera"], Is.EqualTo("Camera A"));
        }
        Assert.That(events, Has.Count.EqualTo(3));
        Assert.That(events[^1], Is.EqualTo("close inputs"));
    }

    [Test]
    public async Task CancellationBeforeOpeningPreservesThePendingImageForRetry()
    {
        using var cancellation = new CancellationTokenSource();
        int opened = 0;
        IEnumerable<Func<Stream>> Sources()
        {
            cancellation.Cancel();
            yield return () =>
            {
                opened++;
                return new MemoryStream(Jpeg("Camera A"));
            };
        }

        await using var rows = Builder().WithTag<string>(ExifTag.Model, "Camera").Build().ToDbDataReader(ReaderSource.From(Sources()));
        await Assert.ThatAsync(async () => { await rows.ReadAsync(cancellation.Token); }, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(opened, Is.Zero);
        Assert.That(await rows.ReadAsync(), Is.True);
        Assert.That(opened, Is.EqualTo(1));
        Assert.That(rows.GetString(0), Is.EqualTo("Camera A"));
    }

    [Test]
    public void ExplicitStagesComposeAndCloseInReverseOrder()
    {
        var events = new List<string>();
        var reader = new ExifReaderBuilder()
            .WithExtractor(new ObservedExtractor(events))
            .WithExtractor(JpegExtractor())
            .WithTag<string>(ExifTag.Model, "Camera")
            .Build();

        using var rows = reader.ToDataReader(ReaderSource.From([() => new TrackedImage(events, "Source")]));
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows["Camera"], Is.EqualTo("Extracted JPEG"));
        Assert.That(events, Is.EqualTo(new[] { "open stage", "close stage", "close image" }));
    }

    [Test]
    public void ReadsAForwardOnlyImageWithoutTouchingBytesAfterTheExifSegment()
    {
        using var source = new MetadataOnlyInput(Jpeg("Short Reads")[..^2]);
        var media = Builder().WithTag<string>(ExifTag.Model, "Camera").Build();
        using var rows = media.ToDataReader(ReaderSource.From([() => source]));

        Assert.That(rows.Read(), Is.True);
        Assert.That(rows["Camera"], Is.EqualTo("Short Reads"));
        Assert.That(source.CanRead, Is.False);
    }

    [Test]
    public void BuildRequiresAnExplicitExtractorAndSnapshotsDeclarations()
    {
        var builder = new ExifReaderBuilder().WithTag<string>(ExifTag.Model, "Camera");
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        builder.WithExtractor(JpegExtractor());
        var first = builder.Build();

        Assert.Throws<ArgumentException>(() => builder.WithTag<int>(ExifTag.Orientation, "CAMERA"));
        Assert.Throws<ArgumentException>(() => builder.WithTag<int>("", 42, "Invalid"));
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithTag<int>("IFD0", 42, "Invalid", 0));
        builder.WithTag<int>(ExifTag.Orientation, "Orientation");
        using var rows = first.ToDataReader(ReaderSource.From(Array.Empty<Func<Stream>>()));
        Assert.That(rows.FieldCount, Is.EqualTo(1));
        Assert.That(rows.Read(), Is.False);
        Assert.That(rows.Read(), Is.False);
    }

    [Test]
    public void ExtractionFailureClosesTheImageAndDoesNotPublishARecord()
    {
        using var invalid = new MemoryStream([0xFF, 0xD8, 0xFF, 0xD9]);
        using var rows = Builder().WithTag<string>(ExifTag.Model, "Camera").Build().ToDataReader(ReaderSource.From([() => invalid]));

        Assert.Throws<InvalidDataException>(() => rows.Read());
        Assert.That(invalid.CanRead, Is.False);
        Assert.Throws<InvalidOperationException>(() => rows.GetValue(0));
    }

    [Test]
    public void FailedConversionNamesTheRequestedColumn()
    {
        using var rows = Builder().WithTag<int>(ExifTag.Model, "CameraNumber")
            .Build().ToDataReader(ReaderSource.From([() => new MemoryStream(Jpeg("Camera A"))]));
        Assert.That(() => rows.Read(), Throws.TypeOf<InvalidCastException>().With.Message.Contains("CameraNumber"));
    }

    private static ExifReaderBuilder Builder() => new ExifReaderBuilder().WithExtractor(JpegExtractor());
    private static JpegSegmentExtractor JpegExtractor() => new(0xE1, "Exif\0\0"u8, stripIdentifier: true);

    private sealed class TrackedImage(List<string> events, string camera, string label = "image") : MemoryStream(Jpeg(camera))
    {
        private bool _disposed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                events.Add("close " + label);
                _disposed = true;
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                events.Add("close " + label + " asynchronously");
                _disposed = true;
            }
            return base.DisposeAsync();
        }
    }

    private sealed class MetadataOnlyInput(byte[] jpegHeader) : Stream
    {
        private readonly MemoryStream _source = new(jpegHeader);
        public override bool CanRead => _source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_source.Position == _source.Length)
                throw new AssertionException("Unexpected attempt to read JPEG data after the selected APP1 segment.");
            return _source.Read(buffer[..Math.Min(buffer.Length, 3)]);
        }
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

    private sealed class ObservedExtractor(List<string> events) : IExtractor
    {
        public Stream Extract(Stream source)
        {
            events.Add("open stage");
            return new TrackedImage(events, "Extracted JPEG", "stage");
        }
    }
}
