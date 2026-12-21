using System.Data.Common;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Parquet;

public sealed partial class ParquetReader : DbRowReader<ParquetDataReader>
{
    public override DbDataReader ToDbDataReader(ReaderSource source) => ToDataReader(source);

    public ParquetDataReader ToDataReader(ReaderSource source, IReadOnlyList<string>? columns = null)
        => ReaderSourceOperations.Open(source, nameof(ParquetReader), stream => OpenDataReader(stream, columns), seekable: true);

    public override async ValueTask<DbDataReader> ToDbDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => await ToDataReaderAsync(source, cancellationToken: cancellationToken).ConfigureAwait(false);

    public ValueTask<ParquetDataReader> ToDataReaderAsync(ReaderSource source, IReadOnlyList<string>? columns = null,
        CancellationToken cancellationToken = default)
        => ReaderSourceOperations.OpenAsync(source, nameof(ParquetReader), (stream, token) =>
            new ValueTask<ParquetDataReader>(Task.Run(() => OpenAsyncRows(stream, columns, token), token)),
            cancellationToken, seekable: true);

    private static ParquetDataReader OpenAsyncRows(Stream stream, IReadOnlyList<string>? columns, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var input = new AsyncParquetInput(stream) { CancellationToken = token };
        try
        {
            return new(new ParquetSharp.ParquetFileReader(input, leaveOpen: true), columns, input, stream, token);
        }
        catch
        {
            token.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            input.CancellationToken = default;
        }
    }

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
