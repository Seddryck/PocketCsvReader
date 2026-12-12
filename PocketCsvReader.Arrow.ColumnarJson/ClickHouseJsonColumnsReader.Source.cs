using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow.ColumnarJson;

public sealed partial class ClickHouseJsonColumnsReader
{
    public IArrowArrayStream ToArrowStream(ReaderSource source)
        => OpenSingle(source, false, default, static (stream, token) => stream.OpenAsync(token)).GetAwaiter().GetResult();

    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => OpenSingle(source, true, cancellationToken, static (stream, token) => stream.OpenAsync(token));

    public IArrowRecordStream ToLazyArrowStream(ReaderSource source)
        => OpenSingle(source, false, default, static (stream, token) => stream.OpenLazyAsync(token)).GetAwaiter().GetResult();

    public ValueTask<IArrowRecordStream> ToLazyArrowStreamAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => OpenSingle(source, true, cancellationToken, static (stream, token) => stream.OpenLazyAsync(token));

    public IEnumerable<RecordBatch> ToArrowBatches(ReaderSource source)
        => ArrowSourceOperations.Batches(source, nameof(ClickHouseJsonColumnsReader), allowsText: true,
            (input, useAsync, token) => OpenInput(input, useAsync, token, static (stream, ct) => stream.OpenAsync(ct)));

    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => ArrowSourceOperations.BatchesAsync(source, nameof(ClickHouseJsonColumnsReader), allowsText: true,
            (input, useAsync, token) => OpenInput(input, useAsync, token, static (stream, ct) => stream.OpenAsync(ct)),
            cancellationToken);

    private ValueTask<T> OpenSingle<T>(ReaderSource source, bool useAsync, CancellationToken token,
        Func<JsonBatchStream, CancellationToken, ValueTask<T>> open)
    {
        ArgumentNullException.ThrowIfNull(source);
        return OpenInput(source.GetSingle(nameof(ClickHouseJsonColumnsReader), allowsText: true, useAsync), useAsync, token, open);
    }

    private ValueTask<T> OpenInput<T>(ReaderSource.Input input, bool useAsync, CancellationToken token,
        Func<JsonBatchStream, CancellationToken, ValueTask<T>> open)
    {
        token.ThrowIfCancellationRequested();
        return input.OpenText is { } text
            ? open(new ColumnsStream(text(), input.LeaveTextOpen, useAsync, _schema), token)
            : ReaderSourceOperations.UseBytes(input, nameof(ClickHouseJsonColumnsReader), useAsync, seekable: false, token,
                stream => open(new ColumnsStream(stream, false, useAsync, _schema), token));
    }
}
