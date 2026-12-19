using System.Data.Common;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Avro;

public sealed partial class AvroReader : IRowReader
{
    public DbDataReader ToDbDataReader(ReaderSource source) => ToDataReader(source);

    public AvroDataReader ToDataReader(ReaderSource source, IReadOnlyList<string>? columns = null)
        => ReaderSourceOperations.Open(source, nameof(AvroReader), stream => OpenDataReader(stream, columns));

    public async ValueTask<DbDataReader> ToDbDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => await ToDataReaderAsync(source, cancellationToken: cancellationToken).ConfigureAwait(false);

    public async ValueTask<AvroDataReader> ToDataReaderAsync(ReaderSource source, IReadOnlyList<string>? columns = null,
        CancellationToken cancellationToken = default)
        => new(await ToArrowStreamAsync(source, DataReaderBatchSize, cancellationToken).ConfigureAwait(false), columns, UseClrLogicalTypes);

    public SchemaResult ReadSchema(ReaderSource source)
        => ReaderSourceOperations.Open(source, nameof(AvroReader), stream => ReadSchema(stream));

    public IArrowArrayStream ToArrowStream(ReaderSource source, int batchSize = DefaultBatchSize)
        => ReaderSourceOperations.Open(source, nameof(AvroReader), stream => ToArrowStream(stream, batchSize));

    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(ReaderSource source, int batchSize = DefaultBatchSize,
        CancellationToken cancellationToken = default)
        => ReaderSourceOperations.OpenAsync(source, nameof(AvroReader),
            (stream, token) => ToArrowStreamAsync(stream, batchSize, cancellationToken: token), cancellationToken);

    public IEnumerable<RecordBatch> ToArrowBatches(ReaderSource source, int batchSize = DefaultBatchSize)
        => ArrowSourceOperations.Batches(source, nameof(AvroReader), allowsText: false,
            (input, _, token) => OpenSourceBatch(input, false, batchSize, token));

    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(ReaderSource source, int batchSize = DefaultBatchSize,
        CancellationToken cancellationToken = default)
        => ArrowSourceOperations.BatchesAsync(source, nameof(AvroReader), allowsText: false,
            (input, _, token) => OpenSourceBatch(input, true, batchSize, token), cancellationToken);

    private ValueTask<IArrowArrayStream> OpenSourceBatch(ReaderSource.Input input, bool asynchronous, int batchSize,
        CancellationToken token)
        => ReaderSourceOperations.UseBytes(input, nameof(AvroReader), asynchronous, seekable: false, token,
            stream => asynchronous ? ToArrowStreamAsync(stream, batchSize, cancellationToken: token)
                : new(ToArrowStream(stream, batchSize)));
}

