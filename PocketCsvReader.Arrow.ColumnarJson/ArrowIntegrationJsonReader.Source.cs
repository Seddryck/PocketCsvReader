using System.Data.Common;
using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow.ColumnarJson;

public sealed partial class ArrowIntegrationJsonReader : DbRowReader<ArrowDataReader>
{
    public ArrowDataReader ToDataReader(ReaderSource source) => new(ToArrowStream(source));

    public override DbDataReader ToDbDataReader(ReaderSource source) => ToDataReader(source);

    public async ValueTask<ArrowDataReader> ToDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => new(await ToArrowStreamAsync(source, cancellationToken).ConfigureAwait(false));

    public override async ValueTask<DbDataReader> ToDbDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => await ToDataReaderAsync(source, cancellationToken).ConfigureAwait(false);

    public IArrowArrayStream ToArrowStream(ReaderSource source)
        => OpenSingle(source, false, default, static (stream, token) => stream.OpenAsync(token)).GetAwaiter().GetResult();

    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => OpenSingle(source, true, cancellationToken, static (stream, token) => stream.OpenAsync(token));

    public IArrowRecordStream ToLazyArrowStream(ReaderSource source)
        => OpenSingle(source, false, default, static (stream, token) => stream.OpenLazyAsync(token)).GetAwaiter().GetResult();

    public ValueTask<IArrowRecordStream> ToLazyArrowStreamAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => OpenSingle(source, true, cancellationToken, static (stream, token) => stream.OpenLazyAsync(token));

    public IEnumerable<RecordBatch> ToArrowBatches(ReaderSource source)
        => ArrowSourceOperations.Batches(source, nameof(ArrowIntegrationJsonReader), allowsText: true,
            (input, useAsync, token) => OpenInput(input, useAsync, token, static (stream, ct) => stream.OpenAsync(ct)));

    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => ArrowSourceOperations.BatchesAsync(source, nameof(ArrowIntegrationJsonReader), allowsText: true,
            (input, useAsync, token) => OpenInput(input, useAsync, token, static (stream, ct) => stream.OpenAsync(ct)),
            cancellationToken);

    private ValueTask<T> OpenSingle<T>(ReaderSource source, bool useAsync, CancellationToken token,
        Func<JsonBatchStream, CancellationToken, ValueTask<T>> open)
    {
        ArgumentNullException.ThrowIfNull(source);
        return OpenInput(source.GetSingle(nameof(ArrowIntegrationJsonReader), allowsText: true, useAsync), useAsync, token, open);
    }

    private ValueTask<T> OpenInput<T>(ReaderSource.Input input, bool useAsync, CancellationToken token,
        Func<JsonBatchStream, CancellationToken, ValueTask<T>> open)
    {
        token.ThrowIfCancellationRequested();
        return input.OpenText is { } text
            ? open(new FixtureStream(text(), input.LeaveTextOpen, useAsync), token)
            : ReaderSourceOperations.UseBytes(input, nameof(ArrowIntegrationJsonReader), useAsync, seekable: false, token,
                stream => open(new FixtureStream(stream, false, useAsync), token));
    }
}
