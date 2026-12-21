using System.Data.Common;
using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow.NetCdf;

public sealed partial class NetCdfCdlReader : DbRowReader<ArrowDataReader>
{
    public ArrowDataReader ToDataReader(ReaderSource source) => new(ToArrowStream(source));

    public override DbDataReader ToDbDataReader(ReaderSource source) => ToDataReader(source);

    public async ValueTask<ArrowDataReader> ToDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => new(await ToArrowStreamAsync(source, cancellationToken).ConfigureAwait(false));

    public override async ValueTask<DbDataReader> ToDbDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
        => await ToDataReaderAsync(source, cancellationToken).ConfigureAwait(false);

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
