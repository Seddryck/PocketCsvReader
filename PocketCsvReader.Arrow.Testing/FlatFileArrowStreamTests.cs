using System.Text;
using Apache.Arrow;
using Apache.Arrow.Types;
using NUnit.Framework;
using PocketCsvReader.Configuration;
using PocketCsvReader.Json;
using PocketCsvReader.Json.Configuration;

namespace PocketCsvReader.Arrow.Testing;

[TestFixture]
public class FlatFileArrowStreamTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task HeaderOnlyFile_ExposesProjectedSchemaBeforeReading(bool asynchronous)
    {
        var filename = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(filename, "Id,Unused,Name\n");
            var csv = CreateCsvReader();
            using (var arrow = asynchronous ? await csv.ToArrowStreamAsync(filename) : csv.ToArrowStream(filename))
            {
                AssertProjectedSchema(arrow.Schema);
                Assert.That(await arrow.ReadNextRecordBatchAsync(), Is.Null);
                Assert.That(await arrow.ReadNextRecordBatchAsync(), Is.Null);
            }

            using var exclusive = File.Open(filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.That(exclusive.Length, Is.Positive);
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Stream_MatchesBatchApiForProjectedTypedAndNullableColumns(bool asynchronous)
    {
        const string data = "Id,Unused,Name\n7,unparsed,Ada\n8,unparsed,NULL\n9,unparsed,Lin";
        var csv = CreateCsvReader();
        using var batchInput = new MemoryStream(Encoding.UTF8.GetBytes(data));
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(data));
        using var arrow = asynchronous ? await csv.ToArrowStreamAsync(input, batchSize: 2) : csv.ToArrowStream(input, batchSize: 2);

        AssertProjectedSchema(arrow.Schema);
        foreach (var expected in csv.ToArrowBatches(batchInput, batchSize: 2))
        {
            using var owned = expected;
            using var actual = await arrow.ReadNextRecordBatchAsync();
            Assert.That(actual, Is.Not.Null);
            Assert.That(actual!.Schema, Is.SameAs(arrow.Schema));
            Assert.That(actual.Length, Is.EqualTo(expected.Length));
            for (var row = 0; row < expected.Length; row++)
            {
                Assert.That(((StringArray)actual.Column(0)).GetString(row),
                    Is.EqualTo(((StringArray)expected.Column(0)).GetString(row)));
                Assert.That(((Int32Array)actual.Column(1)).GetValue(row),
                    Is.EqualTo(((Int32Array)expected.Column(1)).GetValue(row)));
            }
        }

        Assert.That(await arrow.ReadNextRecordBatchAsync(), Is.Null);
    }

    [Test]
    public async Task JsonReader_UsesSharedStreamExtension()
    {
        var reader = new JsonReaderBuilder()
            .WithSchema(schema => schema.Named().WithField<int>("Id").WithField<string>("Name"))
            .Build();
        using var input = new MemoryStream("""[{"Id":7,"Name":"Ada"}]"""u8.ToArray());
        using var arrow = await reader.ToArrowStreamAsync(input);

        Assert.That(arrow.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Id", "Name" }));
        using var batch = await arrow.ReadNextRecordBatchAsync();
        Assert.That(((Int32Array)batch!.Column(0)).GetValue(0), Is.EqualTo(7));
    }

    [Test]
    public async Task CsvFileQuery_StreamsMatchingRowsAndOwnsItsInput()
    {
        using var input = new MemoryStream("Id,Unused,Name\n7,x,Ada\n8,y,Lin\n9,z,Grace\n"u8.ToArray());
        var query = new CsvReaderBuilder()
            .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
            .WithSchema(s => s.Named().WithField<int>("Id").WithField<string>("Name"))
            .WithProjection("Name", "Id")
            .WithFilter<int>("Id", id => id != 8)
            .FromFiles([FileSource.Partitioned("orders.csv", 0, () => input)]).Build();
        using (var arrow = await query.ToArrowStreamAsync(batchSize: 1))
        {
            AssertProjectedSchema(arrow.Schema);
            using var first = await arrow.ReadNextRecordBatchAsync();
            using var second = await arrow.ReadNextRecordBatchAsync();
            Assert.That(((StringArray)first!.Column(0)).GetString(0), Is.EqualTo("Ada"));
            Assert.That(((Int32Array)second!.Column(1)).GetValue(0), Is.EqualTo(9));
            Assert.That(await arrow.ReadNextRecordBatchAsync(), Is.Null);
        }

        Assert.That(input.CanRead, Is.False);
    }

    [Test]
    public async Task CsvFileQuery_WithoutMatches_ExposesAnEmptyStream()
    {
        using var input = new MemoryStream("Id\n7\n"u8.ToArray());
        var query = new CsvReaderBuilder()
            .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
            .WithSchema(s => s.Named().WithField<int>("Id"))
            .WithFilter<int>("Id", _ => false)
            .FromFiles([FileSource.Partitioned("orders.csv", 0, () => input)]).Build();

        using var arrow = await query.ToArrowStreamAsync();
        Assert.That(arrow.Schema.FieldsList, Is.Empty);
        Assert.That(await arrow.ReadNextRecordBatchAsync(), Is.Null);
    }

    [Test]
    public async Task AsyncStream_ReadsIncrementallyAndDisposesAfterEarlyExit()
    {
        using var input = new AsyncOnlyStream("Id,Unused,Name\n" + string.Concat(Enumerable.Repeat("7,unparsed,Ada\n", 10_000)));
        var arrow = await CreateCsvReader().ToArrowStreamAsync(input, batchSize: 2);
        using (arrow)
        {
            AssertProjectedSchema(arrow.Schema);
            Assert.That(input.IsFullyRead, Is.False);
            using var batch = await arrow.ReadNextRecordBatchAsync();
            Assert.That(batch!.Length, Is.EqualTo(2));
            Assert.That(input.IsFullyRead, Is.False);
        }

        Assert.That(input.CanRead, Is.False);
        await Assert.ThatAsync(async () => await arrow.ReadNextRecordBatchAsync(), Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public async Task AsyncOpen_WhenCancelledDuringInput_ReleasesReader()
    {
        using var cancellation = new CancellationTokenSource();
        using var input = new AsyncOnlyStream("Id,Unused,Name\n7,unparsed,Ada") { BlockReads = true };
        var opening = CreateCsvReader().ToArrowStreamAsync(input, cancellationToken: cancellation.Token).AsTask();
        await input.WaitingForRead.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThatAsync(async () => await opening, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(input.CanRead, Is.False);
    }

    [Test]
    public async Task BatchRead_WhenCancelledDuringInput_ReleasesReader()
    {
        using var cancellation = new CancellationTokenSource();
        using var input = new AsyncOnlyStream("Id,Unused,Name\n" + string.Concat(Enumerable.Repeat("7,unparsed,Ada\n", 10_000)));
        using var arrow = await CreateCsvReader().ToArrowStreamAsync(input, batchSize: 10_000);
        input.BlockReads = true;
        var reading = arrow.ReadNextRecordBatchAsync(cancellation.Token).AsTask();
        await input.WaitingForRead.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThatAsync(async () => await reading, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(input.CanRead, Is.False);
    }

    private static CsvReader CreateCsvReader()
        => new CsvReaderBuilder()
            .WithDialect(d => d.WithDelimiter(',').WithLineTerminator("\n").WithHeader().WithNullSequence("NULL"))
            .WithSchema(s => s.Indexed().WithField<int>().WithField<int>().WithField<string>())
            .WithProjection("Name", "Id")
            .Build();

    private static void AssertProjectedSchema(Schema schema)
    {
        Assert.That(schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Name", "Id" }));
        Assert.That(schema.FieldsList[0].DataType, Is.TypeOf<StringType>());
        Assert.That(schema.FieldsList[1].DataType, Is.TypeOf<Int32Type>());
    }

    private sealed class AsyncOnlyStream(string text) : Stream
    {
        private readonly MemoryStream _input = new(Encoding.UTF8.GetBytes(text));

        public bool BlockReads { get; set; }
        public bool IsFullyRead => _input.Position == _input.Length;
        public TaskCompletionSource WaitingForRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => _input.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new AssertionException("Expected async I/O.");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (BlockReads)
            {
                WaitingForRead.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return _input.Read(buffer.Span[..Math.Min(buffer.Length, 64)]);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _input.Dispose();
            base.Dispose(disposing);
        }
    }
}
