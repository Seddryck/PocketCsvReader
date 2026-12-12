using System.Data.Common;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Parquet;

public sealed partial class ParquetReader : IRowReader
{
    public DbDataReader ToDbDataReader(ReaderSource source) => ToDataReader(source);

    public ParquetDataReader ToDataReader(ReaderSource source, IReadOnlyList<string>? columns = null)
        => ReaderSourceOperations.Open(source, nameof(ParquetReader), stream => OpenDataReader(stream, columns), seekable: true);

    public SchemaResult ReadSchema(ReaderSource source)
        => ReaderSourceOperations.Open(source, nameof(ParquetReader), stream => ReadSchema(stream), seekable: true);

    public IArrowArrayStream ToArrowStream(ReaderSource source, int batchSize = DefaultArrowBatchSize)
        => ReaderSourceOperations.Open(source, nameof(ParquetReader), stream => ToArrowStream(stream, batchSize), seekable: true);

    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(ReaderSource source, int batchSize = DefaultArrowBatchSize,
        CancellationToken cancellationToken = default)
        => ReaderSourceOperations.OpenAsync(source, nameof(ParquetReader),
            (stream, token) => ToArrowStreamAsync(stream, batchSize, cancellationToken: token), cancellationToken, seekable: true);

    public IEnumerable<RecordBatch> ToArrowBatches(ReaderSource source, int batchSize = DefaultArrowBatchSize)
        => ArrowSourceOperations.Batches(source, nameof(ParquetReader), allowsText: false,
            (input, _, token) => OpenSourceBatch(input, false, batchSize, token));

    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(ReaderSource source, int batchSize = DefaultArrowBatchSize,
        CancellationToken cancellationToken = default)
        => ArrowSourceOperations.BatchesAsync(source, nameof(ParquetReader), allowsText: false,
            (input, _, token) => OpenSourceBatch(input, true, batchSize, token), cancellationToken);

    private ValueTask<IArrowArrayStream> OpenSourceBatch(ReaderSource.Input input, bool asynchronous, int batchSize,
        CancellationToken token)
        => ReaderSourceOperations.UseBytes(input, nameof(ParquetReader), asynchronous, seekable: true, token,
            stream => asynchronous ? ToArrowStreamAsync(stream, batchSize, cancellationToken: token)
                : new(ToArrowStream(stream, batchSize)));
}
