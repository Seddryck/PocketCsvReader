using System.Globalization;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Apache.DataFusion;
using PocketCsvReader;
using PocketCsvReader.Arrow;
using PocketCsvReader.Configuration;
using PocketCsvReader.Indexing;

namespace PocketCsvDataFusion;

internal sealed class CsvStreamingTableProvider : StreamingTableProvider
{
    private static readonly NamedPartitions EmptyPartitions = new([]);
    private readonly string[][] _columns;
    private readonly string _lineEnding;
    private readonly string[] _filenames;
    private readonly string? _hiveRoot;
    private readonly Schema _csvSchema;
    private readonly BitmapIndex? _bitmap;
    private readonly string[] _indexColumns;

    public CsvStreamingTableProvider(string[][] columns, string lineEnding, string[] filenames,
        string? hiveRoot, string[] partitionColumns, string[] indexColumns)
    {
        _columns = columns;
        _lineEnding = lineEnding;
        _filenames = filenames;
        _hiveRoot = hiveRoot;
        _indexColumns = indexColumns;
        _csvSchema = new Schema(columns.Select(column => new Field(column[0], column[1] switch
        {
            "string" => StringType.Default,
            "int64" => Int64Type.Default,
            _ => new Decimal128Type(38, 18),
        }, nullable: true)), null);
        Schema = hiveRoot is null ? _csvSchema : new Schema(
            _csvSchema.FieldsList.Concat(partitionColumns.Select(name => new Field(name, StringType.Default, nullable: true))), null);
        if (indexColumns.Length != 0)
        {
            var keys = indexColumns.Select<string, IIndexKey>(name => _csvSchema.GetFieldByName(name).DataType is Int64Type
                ? new IndexKey<long>(name) : new IndexKey<string>(name, comparison: StringComparison.Ordinal)).ToArray();
            _bitmap = new BitmapIndex(keys).WithOptionalIndex();
        }
    }

    public override Schema Schema { get; }

    public override bool SupportsPushdown => true;

    public override IArrowArrayStream Scan() => Scan(StreamingTableScanRequest.Empty);

    public override IArrowArrayStream Scan(StreamingTableScanRequest request)
    {
        var csv = CreateCsvBuilder();
        var partitionFilters = new List<Func<NamedPartitions, bool>>();
        BitmapPredicate? predicate = null;
        foreach (var filter in request.Filters)
        {
            var index = Schema.GetFieldIndex(filter.Column);
            if (index >= _csvSchema.FieldsList.Count)
            {
                var match = ScanFilter.ForString(filter);
                partitionFilters.Add(partitions => partitions.TryGetValue(filter.Column, out var value) && match(value));
            }
            else
            {
                ScanFilter.Apply(csv, Schema.GetFieldByIndex(index), filter);
                if (CreateIndexTerm(filter) is { } term)
                    predicate = predicate is null ? term : predicate.And(term);
            }
        }

        var files = SelectFiles(csv).WithPartitionFilter(partitions =>
            partitionFilters.All(matches => matches(partitions))).EnumerateFiles();
        var outputSchema = request.HasProjection ? new Schema(request.Projection.Select(Schema.GetFieldByName), null) : Schema;
        var ordinals = outputSchema.FieldsList.Select(field => _csvSchema.GetFieldIndex(field.Name)).ToArray();
        return new CsvFileStream(csv.Build(), _csvSchema, outputSchema, ordinals, files.GetEnumerator(),
            request.Limit, predicate is null ? null : file => csv.FromFiles([file]).Build().WithIndexedLookup(_bitmap!, predicate));
    }

    public void BuildIndexes()
    {
        var bitmap = _bitmap ?? throw new InvalidOperationException("This table has no bitmap index definition.");
        var csv = CreateCsvBuilder();
        foreach (var file in SelectFiles(csv).EnumerateFiles())
        {
            if (new FileInfo(file.Path).Length > 0)
                csv.FromFiles([file]).Build().BuildIndexes(bitmap);
        }
    }

    private BitmapPredicate? CreateIndexTerm(StreamingTableFilter filter)
    {
        if (filter.Operator != StreamingTableFilterOperator.Equal
            || !_indexColumns.Contains(filter.Column, StringComparer.Ordinal))
            return null;

        if (filter.ValueKind == StreamingTableFilterValueKind.String)
            return BitmapPredicate.Equal(filter.Column, filter.Value);

        return filter.ValueKind == StreamingTableFilterValueKind.Integer
            && long.TryParse(filter.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? BitmapPredicate.Equal(filter.Column, value) : null;
    }

    private CsvFileQuery<NamedPartitions> SelectFiles(CsvReaderBuilder csv)
        => _hiveRoot is null
            ? csv.FromFiles(_filenames.Select(path => FileSource.Partitioned(path, EmptyPartitions))).Build()
            : csv.FromDirectory(_hiveRoot, "*.csv").HiveStyle().Build();

    private CsvReaderBuilder CreateCsvBuilder()
        => new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithDelimiter(',').WithHeader()
                .WithLineTerminator(_lineEnding == "lf" ? "\n" : "\r\n"))
            .WithSchema(schema =>
            {
                var named = schema.Named();
                foreach (var column in _columns)
                {
                    switch (column[1])
                    {
                        case "string":
                            named.WithField<string>(column[0]);
                            break;
                        case "int64":
                            named.WithField<long>(column[0]);
                            break;
                        default:
                            named.WithNumberField<decimal>(column[0]);
                            break;
                    }
                }

                return named;
            })
            .WithProjection(_columns.Select(column => column[0]).ToArray());

    private sealed class CsvFileStream(CsvReader csv, Schema csvSchema, Schema outputSchema, int[] ordinals,
        IEnumerator<PartitionedFile<NamedPartitions>> files, ulong? limit,
        Func<PartitionedFile<NamedPartitions>, CsvFileQuery<NamedPartitions>>? indexedQuery) : IArrowArrayStream
    {
        private IArrowArrayStream? _current;
        private NamedPartitions? _partition;
        private ulong _remaining = limit ?? ulong.MaxValue;
        private bool _disposed;

        public Schema Schema { get; } = outputSchema;

        public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                while (_remaining != 0)
                {
                    if (_current is null)
                    {
                        if (!files.MoveNext())
                            break;
                        var file = files.Current;
                        _partition = file.Partition;
                        _current = await OpenFileAsync(file, cancellationToken).ConfigureAwait(false);
                        if (_current is null)
                            continue;
                    }

                    var batch = await _current.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false);
                    if (batch is not null)
                    {
                        var length = (int)Math.Min((ulong)batch.Length, _remaining);
                        _remaining -= (ulong)length;
                        return ShapeBatch(batch, length);
                    }

                    _current.Dispose();
                    _current = null;
                }

                return null;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private RecordBatch ShapeBatch(RecordBatch batch, int length)
        {
            if (ReferenceEquals(csvSchema, Schema) && length == batch.Length)
                return batch;

            using (batch)
            {
                var arrays = new List<IArrowArray>(ordinals.Length);
                try
                {
                    for (var index = 0; index < ordinals.Length; index++)
                    {
                        var ordinal = ordinals[index];
                        if (ordinal >= 0)
                        {
                            arrays.Add(ArrowArrayFactory.SliceShared(batch.Column(ordinal), 0, length));
                        }
                        else
                        {
                            _partition!.TryGetValue(Schema.FieldsList[index].Name, out var value);
                            var builder = new StringArray.Builder();
                            for (var row = 0; row < length; row++)
                                builder.Append(value);
                            arrays.Add(builder.Build());
                        }
                    }

                    return new RecordBatch(Schema, arrays, length);
                }
                catch
                {
                    foreach (var array in arrays)
                        array.Dispose();
                    throw;
                }
            }
        }

        private async ValueTask<IArrowArrayStream?> OpenFileAsync(PartitionedFile<NamedPartitions> file,
            CancellationToken cancellationToken)
        {
            var filename = file.Path;
            FileStream? input = null;
            IArrowArrayStream? arrow = null;
            try
            {
                var batchSize = (int)Math.Min(_remaining, 4096);
                if (indexedQuery is null)
                {
                    input = File.OpenRead(filename);
                    if (input.Length == 0)
                        return null;

                    arrow = await csv.ToArrowStreamAsync(input, batchSize, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    if (new FileInfo(filename).Length == 0)
                        return null;

                    arrow = await indexedQuery(file).ToArrowStreamAsync(batchSize, cancellationToken).ConfigureAwait(false);
                    if (arrow.Schema.FieldsList.Count == 0)
                    {
                        arrow.Dispose();
                        return null;
                    }
                }

                var fields = arrow.Schema.FieldsList;
                if (fields.Count != csvSchema.FieldsList.Count || !fields.Zip(csvSchema.FieldsList).All(pair =>
                    pair.First.Name == pair.Second.Name && pair.First.DataType.TypeId == pair.Second.DataType.TypeId))
                {
                    throw new InvalidDataException($"The parsed columns in '{filename}' do not match the requested schema.");
                }

                return arrow;
            }
            catch
            {
                arrow?.Dispose();
                throw;
            }
            finally
            {
                if (arrow is null)
                    input?.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                _current?.Dispose();
            }
            finally
            {
                files.Dispose();
            }
        }
    }
}
