using System.Data;
using Apache.Arrow;
using NUnit.Framework;
using ParquetSharp;
using ParquetSharp.Schema;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Parquet.Testing;

public class ParquetReaderTests
{
    [Test]
    public async Task TypedMapping_UsesConcreteReaderAcrossNestedFields()
    {
        var parquet = new ParquetReader();
        var source = ReaderSource.From(() => CreateStructFile());
        static (int Id, long? Zip) Map(ParquetDataReader row)
        {
            int zip = row.GetOrdinal("Shipping.Region.Zip");
            return (row.GetInt32(0), row.IsDBNull(zip) ? null : row.GetInt64(zip));
        }
        var expected = new (int, long?)[] { (1, 67890), (2, null), (3, null), (4, 98765) };
        Assert.That(parquet.To(source, row => Map(row)).ToArray(), Is.EqualTo(expected));
        var actual = new List<(int, long?)>();
        await foreach (var row in parquet.ToAsync(source, Map))
            actual.Add(row);
        Assert.That(actual, Is.EqualTo(expected));
        var scalar = ReaderSource.From(() => CreateFile());
        Assert.That(parquet.To<ParquetRow>(scalar, null).First(), Is.EqualTo(new ParquetRow(1, "same", null)));
        await using var defaults = parquet.ToAsync<ParquetRow>(scalar).GetAsyncEnumerator();
        Assert.That(await defaults.MoveNextAsync(), Is.True);
        Assert.That(defaults.Current, Is.EqualTo(new ParquetRow(1, "same", null)));
    }

    [Test]
    public async Task TypedMapping_AsyncFactoryAndEarlyTermination()
    {
        using var file = CreateFile();
        using var input = new AsyncOnlyParquetInput(file.ToArray());
        var parquet = new ParquetReader();
        await using (var rows = parquet.ToAsync(ReaderSource.From(_ => ValueTask.FromResult<Stream>(input)),
            (ParquetDataReader row) => row.GetInt32(0)).GetAsyncEnumerator())
        {
            Assert.That(input.AsyncReads, Is.Zero);
            Assert.That(await rows.MoveNextAsync(), Is.True);
            Assert.That(rows.Current, Is.EqualTo(1));
            Assert.That(input.AsyncReads, Is.Positive);
        }
        Assert.That(input.CanRead, Is.False);
    }
    [Test]
    public async Task RowReaderContract_ParquetMapsNullableColumnsAndExposesArrow()
    {
        IRowReader parquet = new ParquetReader();
        var source = ReaderSource.From(() => CreateFile());
        Assert.That(parquet.To<ParquetRow>(source).First(), Is.EqualTo(new ParquetRow(1, "same", null)));

        using var arrow = await parquet.ToArrowStreamAsync(source);
        using var batch = (await arrow.ReadNextRecordBatchAsync())!;
        Assert.That(((Int32Array)batch.Column(0)).GetValue(0), Is.EqualTo(1));
        Assert.That(batch.Column(2).IsNull(0), Is.True);
    }

    [Test]
    public async Task AsyncRowsReadFooterAndRowGroupsAsynchronouslyAndDisposeOwnedInput()
    {
        using var file = CreateFile();
        using var input = new AsyncOnlyParquetInput(file.ToArray());
        var source = ReaderSource.From(_ => ValueTask.FromResult<Stream>(input));
        var parquet = new ParquetReader();
        await using (var rows = await parquet.ToDataReaderAsync(source, ["Count", "Id"]))
        {
            var readsAfterOpen = input.AsyncReads;
            Assert.That(readsAfterOpen, Is.Positive);
            Assert.That(await rows.ReadAsync(), Is.True);
            Assert.That(input.AsyncReads, Is.GreaterThan(readsAfterOpen));
            Assert.That(rows.IsDBNull(0), Is.True);
            Assert.That(rows.GetInt32(1), Is.EqualTo(1));
        }
        Assert.That(input.CanRead, Is.False);
    }

    [Test]
    public async Task AsyncRowsObserveCancellationDuringNativeRead()
    {
        using var file = CreateFile();
        using var input = new AsyncOnlyParquetInput(file.ToArray());
        var parquet = new ParquetReader();
        await using var rows = await parquet.ToDataReaderAsync(ReaderSource.From(input));
        input.PauseReads = true;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var read = rows.ReadAsync(cancellation.Token);
        await input.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        Assert.That(async () => await read, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(input.CanRead, Is.True);
    }

    public sealed record ParquetRow(int Id, string Name, int? Count);

    [Test]
    public void ReadSchemaUsesTheFooterAndReportsRepeatedFields()
    {
        using var stream = new MemoryStream();
        using (var writer = new ParquetFileWriter(stream,
            [new Column<long?>("Id"), new Column<int[]>("Values")], leaveOpen: true))
            writer.Close();

        stream.Position = 0;
        var parquet = new ParquetReader();
        var result = parquet.ReadSchema(stream, leaveOpen: true);

        Assert.That(result.Columns.Single(), Is.EqualTo(new SchemaColumn("Id", typeof(long), true)));
        Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("schema.unsupported-column"));
        stream.Position = 0;
        using var rows = parquet.ToDataReader(ReaderSource.From(stream, leaveOpen: false), result.Columns.Select(column => column.Name).ToArray());
        Assert.That(rows.GetFieldType(0), Is.EqualTo(typeof(long)));
        Assert.That(rows.Read(), Is.False);
    }

    [Test]
    public void ReadsProjectedColumnsAcrossCompressedRowGroups()
    {
        using var stream = CreateFile();
        using var reader = new ParquetReader().ToDataReader(ReaderSource.From(stream, leaveOpen: true), ["Count", "Id"]);

        Assert.That(reader.HasRows, Is.True);
        Assert.That(reader.FieldCount, Is.EqualTo(2));
        Assert.That(reader.GetName(0), Is.EqualTo("Count"));
        Assert.That(reader.GetOrdinal("Id"), Is.EqualTo(1));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(int)));
        Assert.That(() => reader.GetValue(0), Throws.InvalidOperationException);

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(1), Is.EqualTo(1));
        Assert.That(reader.IsDBNull(0), Is.True);
        Assert.That(reader["Count"], Is.SameAs(DBNull.Value));

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(20));
        Assert.That(reader.Read(), Is.True);
        var values = new object[2];
        Assert.That(reader.GetValues(values), Is.EqualTo(2));
        Assert.That(values, Is.EqualTo(new object[] { 30, 3 }));
        Assert.That(reader.Read(), Is.False);
        Assert.That(reader.Read(), Is.False);
        Assert.That(() => reader.GetValue(0), Throws.InvalidOperationException);

        reader.Close();
        Assert.That(reader.IsClosed, Is.True);
        Assert.That(stream.CanRead, Is.True);
    }

    [Test]
    public void LoadsTypedDataTableFromFile()
    {
        using var stream = CreateFile();
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(filename, stream.ToArray());
            using var reader = new ParquetReader().ToDataReader(ReaderSource.File(filename));
            using var table = new DataTable();
            table.Load(reader);

            Assert.That(table.Columns.Cast<DataColumn>().Select(column => column.ColumnName),
                Is.EqualTo(new[] { "Id", "Name", "Count" }));
            Assert.That(table.Columns["Id"]!.AllowDBNull, Is.False);
            Assert.That(table.Columns["Count"]!.DataType, Is.EqualTo(typeof(int)));
            Assert.That(table.Rows.Count, Is.EqualTo(3));
            Assert.That(table.Rows[0]["Count"], Is.SameAs(DBNull.Value));
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void EmptyFileHasSchemaAndNoRows()
    {
        using var stream = new MemoryStream();
        using (var writer = new ParquetFileWriter(stream, [new Column<int>("Id")], leaveOpen: true))
            writer.Close();

        stream.Position = 0;
        using var reader = new ParquetReader().ToDataReader(ReaderSource.From(stream, leaveOpen: false));
        Assert.That(reader.GetName(0), Is.EqualTo("Id"));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(int)));
        Assert.That(reader.HasRows, Is.False);
        Assert.That(reader.Read(), Is.False);
        Assert.That(reader.NextResult(), Is.False);
        reader.Close();
        Assert.That(stream.CanRead, Is.False);
    }

    [Test]
    public void RejectsUnknownProjectedColumn()
    {
        using var stream = CreateFile();
        Assert.That(() => new ParquetReader().ToDataReader(ReaderSource.From(stream, leaveOpen: true), ["Missing"]),
            Throws.ArgumentException);
        Assert.That(stream.CanRead, Is.True);
    }

    [Test]
    public void RejectsRepeatedSchemaWithoutProjection()
    {
        using var stream = new MemoryStream();
        using (var writer = new ParquetFileWriter(stream, [new Column<int[]>("Values")], leaveOpen: true))
            writer.Close();

        stream.Position = 0;
        Assert.That(() => new ParquetReader().ToDataReader(ReaderSource.From(stream, leaveOpen: false)), Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void ReadsScalarStructLeavesAndPreservesNullsAndTypes()
    {
        using var stream = CreateStructFile();
        var parquet = new ParquetReader();
        var schema = parquet.ReadSchema(stream, leaveOpen: true);
        Assert.That(schema.Diagnostics, Is.Empty);
        Assert.That(schema.Columns, Is.EqualTo(new[]
        {
            new SchemaColumn("Id", typeof(int), false),
            new SchemaColumn("Address.Zip", typeof(int), true),
            new SchemaColumn("Shipping.Region.Zip", typeof(long), true),
        }));

        stream.Position = 0;
        using var reader = parquet.ToDataReader(ReaderSource.From(stream, leaveOpen: false));
        using var table = new DataTable();
        table.Load(reader);

        Assert.That(table.Columns.Cast<DataColumn>().Select(column => column.ColumnName),
            Is.EqualTo(new[] { "Id", "Address.Zip", "Shipping.Region.Zip" }));
        Assert.That(table.Columns["Address.Zip"]!.DataType, Is.EqualTo(typeof(int)));
        Assert.That(table.Columns["Shipping.Region.Zip"]!.DataType, Is.EqualTo(typeof(long)));
        Assert.That(table.Columns["Shipping.Region.Zip"]!.AllowDBNull, Is.True);
        Assert.That(table.Rows.Cast<DataRow>().Select(row => row.ItemArray), Is.EqualTo(new object[][]
        {
            [1, 12345, 67890L],
            [2, DBNull.Value, DBNull.Value],
            [3, DBNull.Value, DBNull.Value],
            [4, 54321, 98765L],
        }));
    }

    [Test]
    public void ProjectsSameNamedLeavesByExactFullPath()
    {
        using var stream = CreateStructFile();
        var parquet = new ParquetReader();
        foreach (var name in new[] { "Zip", "address.Zip" })
        {
            Assert.That(() => parquet.ToDataReader(ReaderSource.From(stream, leaveOpen: true), [name]), Throws.ArgumentException);
            stream.Position = 0;
        }

        using var reader = parquet.ToDataReader(ReaderSource.From(stream, leaveOpen: false), ["Shipping.Region.Zip", "Address.Zip"]);
        Assert.That(reader.FieldCount, Is.EqualTo(2));
        Assert.That(reader.GetName(0), Is.EqualTo("Shipping.Region.Zip"));
        Assert.That(reader.GetOrdinal("Address.Zip"), Is.EqualTo(1));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt64(0), Is.EqualTo(67890L));
        Assert.That(reader.GetInt32(1), Is.EqualTo(12345));
    }

    [Test]
    public void ReadsBoundedArrowBatchesWithTypedValuesAndNulls()
    {
        using var stream = CreateFile();
        using var batches = new ParquetReader().ToArrowBatches(stream, batchSize: 2, leaveOpen: true).GetEnumerator();

        Assert.That(batches.MoveNext(), Is.True);
        using var first = batches.Current;
        Assert.That(first.Length, Is.EqualTo(2));
        Assert.That(first.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Id", "Name", "Count" }));
        Assert.That(((StringArray)first.Column(1)).GetString(1), Is.EqualTo("same"));
        Assert.That(((Int32Array)first.Column(2)).IsNull(0), Is.True);

        Assert.That(batches.MoveNext(), Is.True);
        using var second = batches.Current;
        Assert.That(second.Length, Is.EqualTo(1));
        Assert.That(((Int32Array)second.Column(0)).GetValue(0), Is.EqualTo(3));
        Assert.That(batches.MoveNext(), Is.False);
        Assert.That(stream.CanRead, Is.True);
        Assert.That(((Int32Array)first.Column(2)).GetValue(1), Is.EqualTo(20));
    }

    [Test]
    public void DisposingArrowEnumeratorEarlyClosesOwnedStream()
    {
        using var stream = CreateFile();
        var batches = new ParquetReader().ToArrowBatches(stream, batchSize: 1);
        Assert.That(stream.CanRead, Is.True);
        var enumerator = batches.GetEnumerator();
        Assert.That(enumerator.MoveNext(), Is.True);
        using var batch = enumerator.Current;
        enumerator.Dispose();

        Assert.That(stream.CanRead, Is.False);
        Assert.That(batch.Length, Is.EqualTo(1));
        Assert.That(((Int32Array)batch.Column(0)).GetValue(0), Is.EqualTo(1));
    }

    [Test]
    public void ReadsArrowBatchesFromFile()
    {
        using var stream = CreateFile();
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(filename, stream.ToArray());
            using var batch = new ParquetReader().ToArrowBatches(filename).Single();
            Assert.That(batch.Length, Is.EqualTo(3));
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void FailedArrowOpenClosesOwnedStream()
    {
        using var stream = new MemoryStream([0, 0, 0, 0]);
        using var batches = new ParquetReader().ToArrowBatches(stream).GetEnumerator();
        Assert.That(() => batches.MoveNext(), Throws.Exception);
        Assert.That(stream.CanRead, Is.False);
    }

    [Test]
    public async Task ArrowStreamUsesAsyncOnlyInputForOpeningAndReading()
    {
        using var fixture = CreateFile();
        using var input = new AsyncOnlyParquetInput(fixture.ToArray());
        using var stream = await new ParquetReader().ToArrowStreamAsync(input, batchSize: 2, leaveOpen: true);
        Assert.That(input.AsyncReads, Is.Positive);
        Assert.That(stream.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Id", "Name", "Count" }));

        var readsAfterOpen = input.AsyncReads;
        using var first = await stream.ReadNextRecordBatchAsync();
        using var second = await stream.ReadNextRecordBatchAsync();
        Assert.That(first!.Length, Is.EqualTo(2));
        Assert.That(((Int32Array)second!.Column(0)).GetValue(0), Is.EqualTo(3));
        Assert.That(await stream.ReadNextRecordBatchAsync(), Is.Null);
        Assert.That(input.AsyncReads, Is.GreaterThan(readsAfterOpen));
        stream.Dispose();
        Assert.That(input.CanRead, Is.True);
    }

    [Test]
    public async Task ImplementsArrowStreamSourceForSyncStreamsAndAsyncBatches()
    {
        IArrowStreamSource reader = new ParquetReader();
        using var input = CreateFile();
        using (var stream = reader.ToArrowStream(input))
        using (var batch = await stream.ReadNextRecordBatchAsync())
            Assert.That(batch!.Length, Is.EqualTo(3));
        Assert.That(input.CanRead, Is.False);

        using var fixture = CreateFile();
        using var asyncInput = new AsyncOnlyParquetInput(fixture.ToArray());
        await foreach (var batch in reader.ToArrowBatchesAsync(asyncInput))
        {
            using (batch)
                Assert.That(batch.Length, Is.EqualTo(3));
            break;
        }
        Assert.That(asyncInput.CanRead, Is.False);
    }

    [Test]
    public async Task ReadsArrowBatchesAsyncFromAFile()
    {
        using var fixture = CreateFile();
        var filename = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(filename, fixture.ToArray());
            var lengths = new List<int>();
            await foreach (var batch in new ParquetReader().ToArrowBatchesAsync(filename, batchSize: 2))
            {
                using (batch)
                    lengths.Add(batch.Length);
            }
            Assert.That(lengths, Is.EqualTo(new[] { 2, 1 }));
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public async Task CancellingArrowOpenReleasesOwnedInput()
    {
        using var fixture = CreateFile();
        using var input = new AsyncOnlyParquetInput(fixture.ToArray()) { PauseReads = true };
        using var cancellation = new CancellationTokenSource();
        var pending = new ParquetReader().ToArrowStreamAsync(input, cancellationToken: cancellation.Token).AsTask();

        try
        {
            await input.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cancellation.Cancel();
        }
        await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        Assert.That(input.CanRead, Is.False);
    }

    [Test]
    public async Task CancelsAnInFlightArrowBatchRead()
    {
        using var fixture = CreateFile();
        using var input = new AsyncOnlyParquetInput(fixture.ToArray());
        using var stream = await new ParquetReader().ToArrowStreamAsync(input, batchSize: 1);
        using var cancellation = new CancellationTokenSource();
        input.PauseReads = true;
        var pending = DrainBatches();

        try
        {
            await input.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            cancellation.Cancel();
        }
        await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        stream.Dispose();
        Assert.That(input.CanRead, Is.False);

        async Task DrainBatches()
        {
            while (await stream.ReadNextRecordBatchAsync(cancellation.Token) is { } batch)
                batch.Dispose();
        }
    }

    [Test]
    public async Task CancellingAsyncEnumerationWhileBetweenBatchesClosesInput()
    {
        using var input = CreateFile();
        using var cancellation = new CancellationTokenSource();
        await using var batches = new ParquetReader().ToArrowBatchesAsync(input, batchSize: 1)
            .GetAsyncEnumerator(cancellation.Token);
        Assert.That(await batches.MoveNextAsync(), Is.True);
        batches.Current.Dispose();

        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await batches.MoveNextAsync());
        Assert.That(input.CanRead, Is.False);
    }

    private sealed class AsyncOnlyParquetInput(byte[] data) : Stream
    {
        private readonly MemoryStream _input = new(data, writable: false);

        public bool PauseReads { get; set; }
        public int AsyncReads { get; private set; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => _input.CanRead;
        public override bool CanSeek => _input.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _input.Length;
        public override long Position
        {
            get => _input.Position;
            set => _input.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Synchronous read.");
        public override int Read(Span<byte> buffer) => throw new NotSupportedException("Synchronous read.");

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            AsyncReads++;
            await Task.Yield();
            if (PauseReads)
            {
                ReadStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return await _input.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => _input.Seek(offset, origin);
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _input.Dispose();
            base.Dispose(disposing);
        }
    }

    private static MemoryStream CreateStructFile()
    {
        var stream = new MemoryStream();
        using var id = new PrimitiveNode("Id", Repetition.Required, LogicalType.None(), PhysicalType.Int32);
        using var addressZip = new PrimitiveNode("Zip", Repetition.Optional, LogicalType.None(), PhysicalType.Int32);
        using var address = new GroupNode("Address", Repetition.Optional, [addressZip]);
        using var shippingZip = new PrimitiveNode("Zip", Repetition.Required, LogicalType.None(), PhysicalType.Int64);
        using var region = new GroupNode("Region", Repetition.Optional, [shippingZip]);
        using var shipping = new GroupNode("Shipping", Repetition.Optional, [region]);
        using var schema = new GroupNode("schema", Repetition.Required, [id, address, shipping]);
        using var propertiesBuilder = new WriterPropertiesBuilder();
        using var properties = propertiesBuilder.Build();
        using (var writer = new ParquetFileWriter(stream, schema, properties, leaveOpen: true))
        {
            using (var group = writer.AppendRowGroup())
            {
                using (var column = group.NextColumn().LogicalWriter<int>())
                    column.WriteBatch([1, 2, 3, 4]);
                using (var column = group.NextColumn().LogicalWriter<Nested<int?>?>())
                    column.WriteBatch([new(12345), new(null), null, new(54321)]);
                using (var column = group.NextColumn().LogicalWriter<Nested<Nested<long>?>?>())
                    column.WriteBatch([new(new Nested<long>(67890)), new(null), null, new(new Nested<long>(98765))]);
            }
            writer.Close();
        }

        stream.Position = 0;
        return stream;
    }

    private static MemoryStream CreateFile()
    {
        var stream = new MemoryStream();
        ParquetSharp.Column[] columns = [new Column<int>("Id"), new Column<string>("Name"), new Column<int?>("Count")];
        using (var writer = new ParquetFileWriter(stream, columns, compression: ParquetSharp.Compression.Snappy, leaveOpen: true))
        {
            AppendGroup(writer, [1, 2], ["same", "same"], [null, 20]);
            AppendGroup(writer, [3], ["same"], [30]);
            writer.Close();
        }

        stream.Position = 0;
        return stream;
    }

    private static void AppendGroup(ParquetFileWriter writer, int[] ids, string[] names, int?[] counts)
    {
        using var group = writer.AppendRowGroup();
        using (var column = group.NextColumn().LogicalWriter<int>())
            column.WriteBatch(ids);
        using (var column = group.NextColumn().LogicalWriter<string>())
            column.WriteBatch(names);
        using (var column = group.NextColumn().LogicalWriter<int?>())
            column.WriteBatch(counts);
    }
}
