using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow.NetCdf;

public sealed partial class NetCdfCdlReader
{
    public IArrowArrayStream ToArrowStream(ReaderSource source)
        => OpenSingle(source, false, default).GetAwaiter().GetResult();

    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => OpenSingle(source, true, cancellationToken);

    public IEnumerable<RecordBatch> ToArrowBatches(ReaderSource source)
        => ArrowSourceOperations.Batches(source, nameof(NetCdfCdlReader), allowsText: true, OpenInput);

    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => ArrowSourceOperations.BatchesAsync(source, nameof(NetCdfCdlReader), allowsText: true, OpenInput, cancellationToken);

    private ValueTask<IArrowArrayStream> OpenSingle(ReaderSource source, bool useAsync, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        return OpenInput(source.GetSingle(nameof(NetCdfCdlReader), allowsText: true, useAsync), useAsync, token);
    }

    private ValueTask<IArrowArrayStream> OpenInput(ReaderSource.Input input, bool useAsync, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return input.OpenText is not null
            ? OpenCore(Parse, useAsync, token)
            : ReaderSourceOperations.UseBytes(input, nameof(NetCdfCdlReader), useAsync, seekable: false, token,
                stream => Open(stream, leaveOpen: false, useAsync, token));

        async ValueTask<CdlDataset> Parse(CdlStore store)
        {
            var reader = input.OpenText!();
            try
            {
                return await ParseText(reader, store, useAsync, token).ConfigureAwait(false);
            }
            finally
            {
                if (!input.LeaveTextOpen)
                    reader.Dispose();
            }
        }
    }
}
