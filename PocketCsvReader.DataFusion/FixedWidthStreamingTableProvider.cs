using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.DataFusion;
using PocketCsvReader.Arrow;
using PocketCsvReader.FixedWidth;

namespace PocketCsvReader.DataFusion;

/// <summary>Streams fixed-width files into DataFusion using a configured PocketCsvReader reader.</summary>
/// <remarks>Use a typed reader with stable column names. Header names, when present, must match the
/// configured fields. DataFusion applies SQL filters and projections to the returned Arrow batches.</remarks>
public sealed class FixedWidthStreamingTableProvider : PocketStreamingTableProvider
{
    private readonly FixedWidthReader _reader;
    private readonly string[] _filenames;
    private readonly int _batchSize;

    public FixedWidthStreamingTableProvider(FixedWidthReader reader, IEnumerable<string> filenames, int batchSize = 4096)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(filenames);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        _filenames = filenames.ToArray();
        if (_filenames.Length == 0 || _filenames.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Provide one or more fixed-width filenames.", nameof(filenames));

        _reader = reader;
        _batchSize = batchSize;
        // The fixed-width layout exposes its column metadata before the first read.
        using var metadata = reader.ToDataReader(Stream.Null);
        Schema = ArrowBatchLayout.Create(metadata).Schema;
    }

    public override Schema Schema { get; }

    protected override IArrowArrayStream OpenScan(StreamingTableScanRequest request, Schema outputSchema)
        => new FileScan(_reader, _filenames, outputSchema, _batchSize);

    private sealed class FileScan(FixedWidthReader reader, string[] filenames, Schema schema, int batchSize) : IArrowArrayStream
    {
        private IArrowArrayStream? _active;
        private int _nextFile;
        private bool _disposed;

        public Schema Schema { get; } = schema;

        public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_active is null)
                    {
                        if (_nextFile == filenames.Length)
                            return null;

                        var filename = filenames[_nextFile++];
                        _active = await reader.ToArrowStreamAsync(filename, batchSize, cancellationToken).ConfigureAwait(false);
                        var fields = _active.Schema.FieldsList;
                        if (fields.Count > 0 && !fields.Select(field => field.Name)
                            .SequenceEqual(Schema.FieldsList.Select(field => field.Name)))
                        {
                            throw new InvalidDataException($"Columns in fixed-width file '{filename}' do not match the configured fields.");
                        }
                    }

                    var batch = await _active.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false);
                    if (batch is not null)
                        return batch;

                    _active.Dispose();
                    _active = null;
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _active?.Dispose();
            _active = null;
        }
    }
}
