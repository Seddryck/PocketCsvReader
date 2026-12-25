using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;
using PocketCsvReader.Indexing;
using PocketCsvReader.Json.Configuration;
using PocketCsvReader.Ndjson.Configuration;

namespace PocketCsvReader.Extractors.Testing;

public class ExtractorPipelineTests
{
    [Test]
    public void ReadsNestedTarZipFilesLazilyWithProjection()
    {
        var opened = new List<string>();
        var archive = new TarEntryExtractor("data.zip");
        var entry = new ZipEntryExtractor("customers.csv");
        var builder = Csv().WithProjection("Name")
            .FromFiles(["one.tar", "two.tar", "unused.tar"], path =>
            {
                opened.Add(path);
                byte[] csv = Encoding.UTF8.GetBytes($"Id,Name\n1,{path}\n");
                return new MemoryStream(ExtractorTests.Tar(("data.zip", ExtractorTests.Zip(("customers.csv", csv)))));
            })
            .WithExtractor(archive)
            .WithExtractor(entry);
        var query = builder.Build();
        using var rows = query.ToDataReader();
        Assert.That(opened, Is.Empty);
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows.FieldCount, Is.EqualTo(1));
        Assert.That(rows["Name"], Is.EqualTo("one.tar"));
        Assert.That(opened, Is.EqualTo(new[] { "one.tar" }));
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows["Name"], Is.EqualTo("two.tar"));
        Assert.That(opened, Is.EqualTo(new[] { "one.tar", "two.tar" }));
    }

    [Test]
    public async Task PartitionSelectionPrecedesExtractionAndPreservesSourceIdentity()
    {
        var selected = FileSource.Partitioned("selected.tar", "EU",
            () => new MemoryStream(ExtractorTests.Tar(("data.csv", "Id,Name\n5,Ada\n"u8.ToArray()))));
        var ignored = FileSource.Partitioned("ignored.tar", "US",
            () => throw new AssertionException("Excluded source was opened."));
        var query = Csv().FromFiles(new[] { ignored, selected })
            .WithExtractor(new TarEntryExtractor("data.csv")).Build()
            .WithPartitionFilter(region => region == "EU");
        Assert.That(query.EnumerateFiles().Single().Path, Is.EqualTo("selected.tar"));
        await using var rows = query.ToDbDataReader();
        Assert.That(await rows.ReadAsync(), Is.True);
        Assert.That(rows["Name"], Is.EqualTo("Ada"));
        Assert.That(await rows.ReadAsync(), Is.False);
    }

    [Test]
    public async Task DecompressesOuterContainerThenPayloadAndProbesPayloadEncoding()
    {
        byte[] csv = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Id,Name\n1,Été\n")];
        byte[] tar = ExtractorTests.Tar(("data.csv.gz", Gzip(csv)));
        using var source = ExtractorTests.Input(Gzip(tar), false);
        var reader = Csv().WithExtractor(new TarEntryExtractor("data.csv.gz"))
            .WithContainerCompression("gzip")
            .WithResource(r => r.WithCompression("gz")).Build();

        await using var rows = reader.ToDbDataReader(ReaderSource.From(source, leaveOpen: false));
        Assert.That(await rows.ReadAsync(), Is.True);
        Assert.That(rows["Name"], Is.EqualTo("Été"));
        Assert.That(await rows.ReadAsync(), Is.False);
    }

    [Test]
    public void ReadsOnlyTheSafeTensorsJsonHeaderThroughStandaloneAndJsonReader()
    {
        byte[] json = """{"tensor":{"dtype":"F32","shape":[2],"data_offsets":[0,8]}}"""u8.ToArray();
        byte[] content = [.. new byte[8], .. json, 0xFF, 0xAB];
        BinaryPrimitives.WriteUInt64LittleEndian(content, (ulong)json.Length);
        var extractor = new LengthPrefixedExtractor(prefixSize: 8, maxPayloadSize: 1024);
        using var standalone = new MemoryStream(content);
        using (var header = extractor.Extract(standalone))
            Assert.That(ExtractorTests.Read(header), Is.EqualTo(json));
        Assert.That(standalone.Position, Is.EqualTo(8 + json.Length));
        Assert.That(standalone.ReadByte(), Is.EqualTo(0xFF));

        using var source = ExtractorTests.Input(content, false);
        using var reader = new JsonReaderBuilder().WithRecordPath("$.tensor").WithExtractor(extractor).Build().ToDataReader(source);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetString(reader.GetOrdinal("dtype")), Is.EqualTo("F32"));
        Assert.That(reader.Read(), Is.False);
        Assert.That(source.ReadByte(), Is.EqualTo(0xFF));
    }

    [Test]
    public async Task NdjsonUsesTheSamePipelineAndDatabaseAdapter()
    {
        byte[] bytes = """[{"id":2}]"""u8.ToArray();
        byte[] line = bytes[1..^1];
        var format = new NdjsonReaderBuilder().WithExtractor(new FixedRangeExtractor(1, line.Length)).Build();
        await using var rows = format.ToDbDataReader(ReaderSource.From(ExtractorTests.Input(bytes, false), leaveOpen: false));
        Assert.That(await rows.ReadAsync(), Is.True);
        Assert.That(rows.GetInt32(rows.GetOrdinal("id")), Is.EqualTo(2));
        Assert.That(await rows.ReadAsync(), Is.False);
    }

    [Test]
    public void BuilderSnapshotsStagesAndCsvObjectOutputsUseExtraction()
    {
        var builder = Csv().WithExtractor(new FixedRangeExtractor(1, 14));
        var reader = builder.Build();
        builder.WithExtractor(new FixedRangeExtractor(1, 0));
        using var source = new MemoryStream("!Id,Name\n1,Ada\n!"u8.ToArray());
        var row = reader.To<Customer>(source).Single();
        Assert.That(row, Is.EqualTo(new Customer(1, "Ada")));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DisposesStagesInReverseOrderOnEarlyTermination(bool useAsync)
    {
        var events = new List<string>();
        var reader = Csv().WithExtractor(new Stage("first", events)).WithExtractor(new Stage("second", events)).Build();
        var rows = reader.ToDataReader(new TrackingStream("source", events, "Id,Name\n1,Ada\n2,Grace\n"u8.ToArray()));
        Assert.That(events, Is.Empty);
        Assert.That(useAsync ? await rows.ReadAsync() : rows.Read(), Is.True);
        Assert.That(rows["Name"], Is.EqualTo("Ada"));
        if (useAsync) await rows.DisposeAsync();
        else rows.Dispose();
        rows.Close();
        Assert.That(events, Is.EqualTo(new[] { "open first", "open second", "close second", "close first", "close source" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExtractionFailureDisposesCompletedStagesAndOwnedSource(bool useAsync)
    {
        var events = new List<string>();
        var reader = Csv().WithExtractor(new Stage("first", events))
            .WithExtractor(new Stage("second", events)).WithExtractor(new BrokenStage()).Build();
        using var rows = reader.ToDataReader(new TrackingStream("source", events, "Id,Name\n1,Ada\n"u8.ToArray()));
        if (useAsync) await Assert.ThatAsync(async () => { await rows.ReadAsync(); }, Throws.TypeOf<InvalidDataException>());
        else Assert.Throws<InvalidDataException>(() => rows.Read());
        Assert.That(events, Is.EqualTo(new[] { "open first", "open second", "close second", "close first", "close source" }));
        await rows.DisposeAsync();
        Assert.That(events, Has.Count.EqualTo(5));
    }

    [Test]
    public void ReadFailureAfterInitializationClosesThePipeline()
    {
        var events = new List<string>();
        var reader = Csv().WithExtractor(new Stage("first", events))
            .WithRowFilter(row => row.GetFieldValue<int>("Id") == 1
                ? true
                : throw new InvalidDataException("Test row failure.")).Build();
        using var rows = reader.ToDataReader(new TrackingStream("source", events, "Id,Name\n1,Ada\n2,Grace\n"u8.ToArray()));

        Assert.That(rows.Read(), Is.True);
        Assert.Throws<InvalidDataException>(() => rows.Read());
        Assert.That(events, Is.EqualTo(new[] { "open first", "close first", "close source" }));
        Assert.Throws<ObjectDisposedException>(() => rows.Read());
    }

    [Test]
    public void DisposingAnUnreadReaderSkipsExtractionAndReleasesItsSource()
    {
        var events = new List<string>();
        var reader = Csv().WithExtractor(new Stage("first", events)).Build();
        using (reader.ToDataReader(new TrackingStream("source", events, []))) { }
        Assert.That(events, Is.EqualTo(new[] { "close source" }));
    }

    [Test]
    public void LeavesCallerOwnedObjectStreamOpen()
    {
        var events = new List<string>();
        var reader = Csv().WithExtractor(new Stage("first", events)).Build();
        using var source = new TrackingStream("source", events, "Id,Name\n1,Ada\n"u8.ToArray());
        Assert.That(reader.To<Customer>(source).Single(), Is.EqualTo(new Customer(1, "Ada")));
        Assert.That(events, Is.EqualTo(new[] { "open first", "close first" }));
        Assert.That(source.CanRead, Is.True);
    }

    [Test]
    public async Task ExtractorsCanBeReusedWithIndependentSources()
    {
        var extractor = new ZipEntryExtractor("data.csv");
        async Task<byte[]> Extract(byte value)
        {
            using var source = new MemoryStream(ExtractorTests.Zip(("data.csv", [value])));
            using var payload = extractor.Extract(source);
            using var output = new MemoryStream();
            await payload.CopyToAsync(output);
            return output.ToArray();
        }
        Assert.That(await Extract(8), Is.EqualTo(new byte[] { 8 }));
        var values = await Task.WhenAll(Task.Run(() => Extract(1)), Task.Run(() => Extract(2)));
        Assert.That(values, Is.EqualTo(new byte[][] { [1], [2] }));
    }

    [Test]
    public void RequiredIndexRejectsExtractionAndOptionalIndexScansExtractedContent()
    {
        var reader = Csv().WithExtractor(new FixedRangeExtractor(1, 20)).Build();
        var directory = Directory.CreateTempSubdirectory("pocket-extraction-");
        try
        {
            string path = Path.Combine(directory.FullName, "customers.bin");
            File.WriteAllBytes(path, "!Id,Name\n1,Ada\n2,Eve\n"u8.ToArray());
            var index = new SparseIndex(new IndexKey<int>("Id"), 1).WithRequiredIndex();
            Assert.Throws<NotSupportedException>(() => reader.BuildIndexes(path, index));
            using var rows = reader.WithIndexedLookup(path, index.WithOptionalIndex(), 2);
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows["Name"], Is.EqualTo("Eve"));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static CsvReaderBuilder Csv() => new CsvReaderBuilder()
        .WithDialect(d => d.WithHeader().WithHeaderRepeat().WithLineTerminator("\n"));

    private static byte[] Gzip(byte[] bytes)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(bytes);
        return compressed.ToArray();
    }

    public sealed record Customer(int Id, string Name);

    private sealed class Stage(string name, List<string> events) : IExtractor
    {
        public Stream Extract(Stream source)
        {
            events.Add("open " + name);
            return new TrackingStream(name, events, ExtractorTests.Read(source));
        }
    }

    private sealed class BrokenStage : IExtractor
    {
        public Stream Extract(Stream source) => throw new InvalidDataException("Test failure.");
    }

    private sealed class TrackingStream(string name, List<string> events, byte[] bytes) : MemoryStream(bytes)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) events.Add("close " + name);
            base.Dispose(disposing);
        }
    }
}
