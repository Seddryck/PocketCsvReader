using Apache.Arrow;
using Avro;
using Avro.File;
using Avro.Generic;
using NUnit.Framework;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Avro.Testing;

[TestFixture]
[Platform("Win")]
public class AvroReaderTests
{
    private const string SchemaJson = """
        {"type":"record","name":"event","fields":[
            {"name":"id","type":"long"},
            {"name":"text","type":["null","string"]},
            {"name":"payload","type":"bytes"}
        ]}
        """;

    [Test]
    public async Task TypedMapping_UsesConcreteReaderAndPreservesLegacyCalls()
    {
        var avro = new AvroReader();
        var source = ReaderSource.From(CreateFile(2));
        static (long Id, string Codec) Map(AvroDataReader row) => (row.GetInt64(0), row.WriterSchema.Codec);
        var expected = new[] { (0L, "null"), (1L, "null") };
        Assert.That(avro.To(source, row => Map(row)).ToArray(), Is.EqualTo(expected));
        Assert.That(avro.To(source, Map).ToArray(), Is.EqualTo(expected));
        var actual = new List<(long, string)>();
        await foreach (var value in avro.ToAsync(source, row => (row.GetInt64(0), row.WriterSchema.Codec)))
            actual.Add(value);
        Assert.That(actual, Is.EqualTo(expected));

        Func<System.Data.Common.DbDataReader, long> generic = row => row.GetInt64(0);
        Assert.That(avro.To(source, mapper: generic).ToArray(), Is.EqualTo(new long[] { 0, 1 }));
        Assert.That(avro.To(source, (System.Data.Common.DbDataReader row) => row.GetInt64(0)).ToArray(), Is.EqualTo(new long[] { 0, 1 }));
        Assert.That(avro.To<AvroRow>(source, null).Select(row => row.Id), Is.EqualTo(new long[] { 0, 1 }));
        Assert.That(avro.To<AvroRow>(source).Select(row => row.Id), Is.EqualTo(new long[] { 0, 1 }));
        var defaults = new List<long>();
        await foreach (var row in avro.ToAsync<AvroRow>(source, mapper: null))
            defaults.Add(row.Id);
        Assert.That(defaults, Is.EqualTo(new long[] { 0, 1 }));
        var oldDelegateResults = new List<long>();
        await foreach (var value in avro.ToAsync(source, generic))
            oldDelegateResults.Add(value);
        Assert.That(oldDelegateResults, Is.EqualTo(defaults));
    }

    public sealed record AvroRow(long Id, string? Text, byte[] Payload);

    [TestCase(true)]
    [TestCase(false)]
    public async Task TypedMapping_AsyncInputOwnershipAndCancellation(bool leaveOpen)
    {
        using var input = new ChunkedInput(CreateFile(2), 7, asyncOnly: true);
        using var cancellation = new CancellationTokenSource();
        var avro = new AvroReader();
        int calls = 0;
        var sequence = avro.ToAsync(ReaderSource.From(input, leaveOpen), row =>
        {
            calls++;
            return row.GetInt64(0);
        });
        Assert.That(input.AsyncReads, Is.Zero);
        await using (var rows = sequence.GetAsyncEnumerator(cancellation.Token))
        {
            Assert.That(await rows.MoveNextAsync(), Is.True);
            Assert.That(rows.Current, Is.Zero);
            cancellation.Cancel();
            Assert.That(async () => await rows.MoveNextAsync(), Throws.InstanceOf<OperationCanceledException>());
        }
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(input.Disposed, Is.EqualTo(!leaveOpen));
    }

    [Test]
    public async Task TypedMapping_MapperFailureReleasesOwnedInput()
    {
        using var input = new ChunkedInput(CreateFile(2), 7, asyncOnly: true);
        var avro = new AvroReader();
        await using var rows = avro.ToAsync<int>(ReaderSource.From(input, leaveOpen: false), _ => throw new FormatException()).GetAsyncEnumerator();
        Assert.That(async () => await rows.MoveNextAsync(), Throws.TypeOf<FormatException>());
        Assert.That(input.Disposed, Is.True);
    }

    [Test]
    public void ReorderedWriterFieldsAlignByNameAndIncompatibleHeadersFailEarly()
    {
        const string reordered = """
            {"type":"record","name":"event","fields":[
                {"name":"payload","type":"bytes"},
                {"name":"text","type":["null","string"]},
                {"name":"id","type":"long"}
            ]}
            """;
        var avro = new AvroReader { ValidateAllContainerHeaders = true };
        using var first = new ChunkedInput(CreateFile(0), 7);
        using var second = new ChunkedInput(CreateFile(2, schemaJson: reordered), 7);
        using var rows = avro.ToDataReader(ReaderSource.From(new Stream[] { first, second }));
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows.GetName(0), Is.EqualTo("id"));
        Assert.That(rows.GetInt64(0), Is.Zero);
        Assert.That(rows.IsDBNull(1), Is.True);
        Assert.That(rows.GetValue(2), Is.EqualTo(new byte[] { 3, 0 }));

        var owned = new ChunkedInput(CreateFile(0), 7);
        var incompatible = new ChunkedInput(CreateFile(0, schemaJson: reordered.Replace("\"id\"", "\"other\"")), 7);
        Assert.That(() => avro.ToDataReader(ReaderSource.From(new Stream[] { owned, incompatible }, leaveOpen: false)),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("id"));
        Assert.That(owned.Disposed && incompatible.Disposed, Is.True);
    }
    [Test]
    public async Task ClrLogicalTypeModeExposesNullableDateValues()
    {
        const string json = """
            {"type":"record","name":"event","fields":[
                {"name":"day","type":["null",{"type":"int","logicalType":"date"}]}
            ]}
            """;
        var schema = (RecordSchema)global::Avro.Schema.Parse(json);
        var expected = new DateTime(1969, 12, 31);
        using var output = new MemoryStream();
        using (var writer = DataFileWriter<GenericRecord>.OpenWriter(new GenericDatumWriter<GenericRecord>(schema), output, leaveOpen: true))
        {
            var record = new GenericRecord(schema);
            record.Add("day", null);
            writer.Append(record);
            record.Add("day", expected);
            writer.Append(record);
        }
        using var reader = new AvroReader { UseClrLogicalTypes = true }.ToDataReader(ReaderSource.From(output.ToArray()));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(DateTime)));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.IsDBNull(0), Is.True);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.EqualTo(expected));
        Assert.That(reader.GetDateTime(0).Kind, Is.EqualTo(DateTimeKind.Unspecified));

        var avro = new AvroReader { UseClrLogicalTypes = true };
        var source = ReaderSource.From(output.ToArray());
        static DateTime? Map(AvroDataReader row)
            => row.IsDBNull(0) ? null : row.GetDateTime(0);
        Assert.That(avro.To(source, row => Map(row)).ToArray(), Is.EqualTo(new DateTime?[] { null, expected }));
        var mapped = new List<DateTime?>();
        await foreach (var value in avro.ToAsync(source, Map))
            mapped.Add(value);
        Assert.That(mapped, Is.EqualTo(new DateTime?[] { null, expected }));
    }
    [Test]
    public async Task MultipleForwardOnlyContainersKeepFirstMetadataAndInputOrder()
    {
        var first = new ChunkedInput(CreateFile(0), 7, asyncOnly: true);
        var second = new ChunkedInput(CreateFile(2), 7, asyncOnly: true);
        var third = new ChunkedInput(CreateFile(1), 7, asyncOnly: true);
        var source = ReaderSource.From(new Stream[] { first, second, third }, leaveOpen: false);
        var reader = new AvroReader { ValidateAllContainerHeaders = true };
        using (var rows = await reader.ToDataReaderAsync(source, ["id"]))
        {
            Assert.That(rows.WriterSchema.Fields.Count, Is.EqualTo(3));
            var ids = new List<long>();
            while (await rows.ReadAsync()) ids.Add(rows.GetInt64(0));
            Assert.That(ids, Is.EqualTo(new long[] { 0, 1, 0 }));
        }
        Assert.That(first.Disposed && second.Disposed && third.Disposed, Is.True);
    }
    [Test]
    public void WriterSchemaIsAvailableBeforeReadingAnEmptyForwardOnlyContainer()
    {
        using var input = new ChunkedInput(CreateFile(0), 7);
        using var rows = new AvroReader().ToDataReader(ReaderSource.From(input, leaveOpen: true));
        Assert.That(rows.WriterSchema.Codec, Is.EqualTo("null"));
        Assert.That(rows.WriterSchema.Fields.Select(field => field.Name), Is.EqualTo(new[] { "id", "text", "payload" }));
        Assert.That(rows.WriterSchema.Fields[1].IsNullable, Is.True);
        Assert.That(rows.WriterSchema.Fields[1].PhysicalType, Is.EqualTo("string"));
        Assert.That(rows.WriterSchema.Fields[1].Branches.Count, Is.EqualTo(2));
        rows.WriterSchema.ValidateScalarSchema();
        Assert.That(rows.Read(), Is.False);
    }
    [Test]
    public void RowReaderContract_AvroFormatsNumbersAndBinaryValues()
    {
        IRowReader avro = new AvroReader();
        var source = ReaderSource.From(CreateFile(2));

        Assert.That(avro.ToArrayString(source).First(), Is.EqualTo(new[] { "0", null, "AwA=" }));
        using var table = avro.ToDataTable(source);
        Assert.That(table.Rows[1]["id"], Is.EqualTo("1"));
        Assert.That(table.Rows[0]["text"], Is.SameAs(DBNull.Value));
    }

    [Test]
    public void ReaderSourceTests_AvroAcceptsAForwardOnlyFactory()
    {
        using var input = new ChunkedInput(CreateFile(2), 7);
        var source = ReaderSource.From(() => input);
        var reader = new AvroReader();
        using var rows = reader.ToDataReader(source, ["id"]);
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows.GetInt64(0), Is.EqualTo(0));
    }

    [Test]
    public void ReadSchemaUsesTheWriterSchemaOnForwardOnlyInput()
    {
        using var input = new ChunkedInput(CreateFile(0), 7);
        var result = new AvroReader().ReadSchema(input, leaveOpen: true);

        Assert.That(result.Columns, Is.EqualTo(new[]
        {
            new SchemaColumn("id", typeof(long), false),
            new SchemaColumn("text", typeof(string), true),
            new SchemaColumn("payload", typeof(byte[]), false),
        }));
        Assert.That(input.Disposed, Is.False);
    }

    [Test]
    public async Task AsyncRowsUseAnAsyncFactoryAndReadOnlyAsynchronously()
    {
        var input = new ChunkedInput(CreateFile(2), 7, asyncOnly: true);
        var source = ReaderSource.From(_ => ValueTask.FromResult<Stream>(input));
        IRowReader avro = new AvroReader();

        await foreach (var row in avro.ToObjectArraysAsync(source))
        {
            Assert.That(row, Is.EqualTo(new object?[] { 0L, null, new byte[] { 3, 0 } }));
            break;
        }

        Assert.That(input.AsyncReads, Is.Positive);
        Assert.That(input.Disposed, Is.True);
    }

    [TestCase("null")]
    [TestCase("deflate")]
    [TestCase("snappy")]
    public void ReadsBatchesAcrossShortNonSeekableReads(string codec)
    {
        using var input = new ChunkedInput(CreateFile(19, codec), 7);
        var reader = new AvroReader();
        using var batches = reader.ToArrowBatches(input, batchSize: 4, leaveOpen: true).GetEnumerator();
        Assert.That(batches.MoveNext(), Is.True);
        using var first = batches.Current;
        int total = first.Length;
        while (batches.MoveNext())
        {
            using var batch = batches.Current;
            Assert.That(batch.Length, Is.InRange(1, 4));
            Assert.That(((Int64Array)batch.Column(0)).GetValue(0), Is.EqualTo(total));
            total += batch.Length;
        }
        Assert.That(total, Is.EqualTo(19));
        batches.Dispose();
        Assert.That(input.Disposed, Is.False);
        Assert.That(((StringArray)first.Column(1)).GetString(1), Is.EqualTo("café-1"));
    }

    [Test]
    public async Task AsyncArrowUsesOnlyAsyncReadsAndDisposesOnEarlyExit()
    {
        var input = new ChunkedInput(CreateFile(19), 9, asyncOnly: true);
        await foreach (var batch in new AvroReader().ToArrowBatchesAsync(input, batchSize: 2))
        {
            using (batch)
                Assert.That(batch.Length, Is.EqualTo(2));
            break;
        }
        Assert.That(input.AsyncReads, Is.Positive);
        Assert.That(input.Disposed, Is.True);
    }

    [Test]
    public async Task CanCancelAnInFlightInputRead()
    {
        var input = new BlockingInput();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task opening = new AvroReader().ToArrowStreamAsync(input, cancellationToken: cancellation.Token).AsTask();
        await input.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        Assert.That(async () => await opening, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(input.Disposed, Is.True);
    }

    [Test]
    public async Task OpensFilesThroughTheSameArrowInterface()
    {
        string filename = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(filename, CreateFile(3));
            IArrowStreamSource reader = new AvroReader();
            using var arrow = await reader.ToArrowStreamAsync(filename);
            using var batch = await arrow.ReadNextRecordBatchAsync();
            Assert.That(batch!.Length, Is.EqualTo(3));
            using var rows = new AvroReader().ToDataReader(ReaderSource.File(filename));
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetInt64(0), Is.Zero);
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void ReadsProjectedRowsWithNullsAndBinaryValues()
    {
        using var input = new MemoryStream(CreateFile(3));
        var rows = new AvroReader().ToDataReader(ReaderSource.From(input, leaveOpen: true), ["text", "payload", "id"]);
        using (rows)
        {
            Assert.That(rows.HasRows, Is.True);
            Assert.That(rows.GetFieldType(0), Is.EqualTo(typeof(string)));
            Assert.That(rows.GetFieldType(2), Is.EqualTo(typeof(long)));
            Assert.That(rows.GetOrdinal("id"), Is.EqualTo(2));
            Assert.That(() => rows.GetOrdinal("ID"), Throws.TypeOf<IndexOutOfRangeException>());
            Assert.That(rows.GetSchemaTable().Rows[0]["AllowDBNull"], Is.True);
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetInt64(2), Is.Zero);
            Assert.That(rows.IsDBNull(0), Is.True);
            Assert.That(rows[0], Is.EqualTo(DBNull.Value));
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetString(0), Is.EqualTo("café-1"));
            var oneByte = new byte[1];
            Assert.That(rows.GetBytes(1, 1, oneByte, 0, oneByte.Length), Is.EqualTo(1));
            Assert.That(oneByte[0], Is.EqualTo(1));
            Assert.That(rows.NextResult(), Is.False);
            Assert.That(rows.Read(), Is.False);
        }
        Assert.That(rows.IsClosed, Is.True);
        Assert.That(input.CanRead, Is.True);
    }

    [Test]
    public async Task EmptyFileKeepsItsSchema()
    {
        using var rows = new AvroReader().ToDataReader(ReaderSource.From(CreateFile(0)));
        Assert.That(rows.FieldCount, Is.EqualTo(3));
        Assert.That(rows.HasRows, Is.False);
        Assert.That(rows.Read(), Is.False);

        IRowReader avro = new AvroReader();
        var source = ReaderSource.From(CreateFile(0));
        using var table = avro.ToDataTable(source, DataTableColumnTypes.Schema);
        Assert.That(table.Columns["id"]!.DataType, Is.EqualTo(typeof(long)));
        Assert.That(table.Rows, Is.Empty);

        using var arrow = await avro.ToArrowStreamAsync(source);
        Assert.That(arrow.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "id", "text", "payload" }));
        Assert.That(await arrow.ReadNextRecordBatchAsync(), Is.Null);
    }

    [Test]
    public void MalformedHeaderClosesOwnedInputAndKeepsBorrowedInputOpen()
    {
        var reader = new AvroReader();
        using var owned = new ChunkedInput([1, 2, 3, 4], 4);
        using var borrowed = new ChunkedInput([1, 2, 3, 4], 4);
        Assert.That(() => reader.ToArrowStream(owned), Throws.TypeOf<InvalidDataException>());
        Assert.That(() => reader.ToArrowStream(borrowed, leaveOpen: true), Throws.TypeOf<InvalidDataException>());
        Assert.That(owned.Disposed, Is.True);
        Assert.That(borrowed.Disposed, Is.False);
    }

    [Test]
    public void TruncatedDataIsAnError()
    {
        byte[] file = CreateFile(17);
        using var batches = new AvroReader().ToArrowStream(new MemoryStream(file[..^8]));
        Assert.That(() => batches.ReadNextRecordBatchAsync().GetAwaiter().GetResult(), Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public void RejectsSnappyBlockWithCorruptedChecksum()
    {
        byte[] file = CreateFile(2_000, "snappy");
        // The final block ends with four checksum bytes and a 16-byte sync marker.
        file[^17] ^= 1;
        var avro = new AvroReader();

        Assert.That(() =>
        {
            foreach (var batch in avro.ToArrowBatches(new MemoryStream(file), batchSize: 64))
                batch.Dispose();
        }, Throws.TypeOf<InvalidDataException>().With.Message.Contains("Snappy CRC mismatch"));
    }

    [Test]
    public void CanReadBeforeConsumingTheCompleteFile()
    {
        byte[] file = CreateFile(50_000);
        using var input = new ChunkedInput(file, 4096);
        using var batches = new AvroReader().ToArrowStream(input, batchSize: 128);
        using var batch = batches.ReadNextRecordBatchAsync().GetAwaiter().GetResult();
        Assert.That(batch!.Length, Is.EqualTo(128));
        Assert.That(input.BytesRead, Is.LessThan(file.Length / 2));
    }

    [Test]
    public void NumericRowIterationDoesNotAllocatePerRow()
    {
        const int rowCount = 20_000;
        byte[] file = CreateFile(rowCount);
        var reader = new AvroReader();
        long Sum()
        {
            using var rows = reader.ToDataReader(ReaderSource.From(file), ["id"]);
            long sum = 0;
            while (rows.Read())
                sum += rows.GetInt64(0);
            return sum;
        }

        _ = Sum();
        long before = GC.GetAllocatedBytesForCurrentThread();
        long result = Sum();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(result, Is.EqualTo((long)rowCount * (rowCount - 1) / 2));
        Assert.That(allocated, Is.LessThan(32 * 1024), "The budget allows stream and batch wrappers but no per-row boxing.");
    }

    [Test]
    public async Task AsyncArrowIterationDoesNotAllocatePerRow()
    {
        const int rowCount = 20_000;
        byte[] file = CreateFile(rowCount);
        var reader = new AvroReader();
        async Task<int> Scan()
        {
            int count = 0;
            await foreach (var batch in reader.ToArrowBatchesAsync(new MemoryStream(file), batchSize: 1024))
            {
                using (batch)
                    count += batch.Length;
            }
            return count;
        }

        _ = await Scan();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        int result = await Scan();
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.That(result, Is.EqualTo(rowCount));
        Assert.That(allocated, Is.LessThan(192 * 1024), "The budget allows worker tasks and batch wrappers but no per-row allocation.");
    }

    [Test]
    public void ReadsNestedArrowFieldsAndCanSelectFlatDataReaderColumns()
    {
        const string json = """
            {"type":"record","name":"parent","fields":[
                {"name":"id","type":"long"},
                {"name":"child","type":{"type":"record","name":"nested","fields":[{"name":"value","type":"int"}]}}
            ]}
            """;
        var schema = (RecordSchema)global::Avro.Schema.Parse(json);
        var child = new GenericRecord((RecordSchema)schema.Fields[1].Schema);
        child.Add("value", 42);
        var row = new GenericRecord(schema);
        row.Add("id", 7L);
        row.Add("child", child);
        using var output = new MemoryStream();
        using (var writer = DataFileWriter<GenericRecord>.OpenWriter(new GenericDatumWriter<GenericRecord>(schema),
            output, Codec.CreateCodecFromString("null"), true))
            writer.Append(row);

        byte[] file = output.ToArray();
        using var batch = new AvroReader().ToArrowBatches(new MemoryStream(file)).Single();
        var nested = (StructArray)batch.Column(1);
        Assert.That(((Int32Array)nested.Fields[0]).GetValue(0), Is.EqualTo(42));

        using var rows = new AvroReader().ToDataReader(ReaderSource.From(file), ["id"]);
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows.GetInt64(0), Is.EqualTo(7));
        Assert.That(() => new AvroReader().ToDataReader(ReaderSource.From(file)), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void RepeatedStringsAndTypedDatesStayCorrectAcrossBatchesWithoutPerRowAllocation()
    {
        const int rowCount = 70_000;
        const string json = """
            {"type":"record","name":"event","fields":[
                {"name":"text","type":["null","string"]},
                {"name":"day","type":["null",{"type":"int","logicalType":"date"}]}
            ]}
            """;
        var schema = (RecordSchema)global::Avro.Schema.Parse(json);
        var expectedDay = new DateTime(1969, 12, 31);
        var longText = new string('é', 129);
        using var output = new MemoryStream();
        using (var writer = DataFileWriter<GenericRecord>.OpenWriter(new GenericDatumWriter<GenericRecord>(schema),
            output, leaveOpen: true))
        {
            var row = new GenericRecord(schema);
            row.Add(0, null);
            row.Add(1, null);
            writer.Append(row);
            row.Add(0, string.Empty);
            row.Add(1, expectedDay);
            writer.Append(row);
            row.Add(0, longText);
            writer.Append(row);
            row.Add(0, "café");
            for (int i = 0; i < rowCount; i++)
                writer.Append(row);
        }

        byte[] file = output.ToArray();
        var avro = new AvroReader();
        using (var rows = avro.ToDataReader(ReaderSource.From(file), ["day", "text"]))
        {
            Assert.That(rows.Read(), Is.True);
            Assert.That(() => rows.GetDateTime(0), Throws.TypeOf<InvalidCastException>());
            Assert.That(() => rows.GetString(1), Throws.TypeOf<InvalidCastException>());
            Assert.That(rows.GetValue(1), Is.EqualTo(DBNull.Value));
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetString(1), Is.Empty);
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetString(1), Is.EqualTo(longText));
        }

        int Scan()
        {
            using var rows = avro.ToDataReader(ReaderSource.From(file), ["day", "text"]);
            rows.Read();
            rows.Read();
            rows.Read();
            int count = 0;
            while (rows.Read())
            {
                if (rows.GetDateTime(0) != expectedDay || rows.GetString(1) != "café" || (string)rows.GetValue(1) != "café")
                    throw new InvalidOperationException("Avro field value changed.");
                count++;
            }

            return count;
        }

        _ = Scan();
        long before = GC.GetAllocatedBytesForCurrentThread();
        int count = Scan();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(count, Is.EqualTo(rowCount));
        Assert.That(allocated, Is.LessThan(600 * 1024), "The budget allows the bounded string pool and batch wrappers.");
    }

    private static byte[] CreateFile(int rows, string codec = "null", string schemaJson = SchemaJson)
    {
        var schema = (RecordSchema)global::Avro.Schema.Parse(schemaJson);
        using var output = new MemoryStream();
        using (var writer = DataFileWriter<GenericRecord>.OpenWriter(new GenericDatumWriter<GenericRecord>(schema),
            output, Codec.CreateCodecFromString(codec), true))
        {
            writer.SetSyncInterval(256);
            var record = new GenericRecord(schema);
            for (int row = 0; row < rows; row++)
            {
                record.Add("id", (long)row);
                record.Add("text", row % 2 == 0 ? null : $"café-{row}");
                record.Add("payload", new byte[] { 3, unchecked((byte)row) });
                writer.Append(record);
            }
        }
        return output.ToArray();
    }

    private class ChunkedInput(byte[] data, int chunkSize, bool asyncOnly = false) : Stream
    {
        private int _position;

        public bool Disposed { get; private set; }

        public int AsyncReads { get; private set; }

        public int BytesRead => _position;

        public override bool CanRead => !Disposed;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer)
            => asyncOnly ? throw new InvalidOperationException("Synchronous input read.") : Copy(buffer);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AsyncReads++;
            return new ValueTask<int>(Copy(buffer.Span));
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing) => Disposed = true;

        private int Copy(Span<byte> buffer)
        {
            int count = Math.Min(Math.Min(buffer.Length, chunkSize), data.Length - _position);
            data.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }

    private sealed class BlockingInput() : ChunkedInput([], 1, asyncOnly: true)
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
