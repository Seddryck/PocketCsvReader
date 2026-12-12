using System.Runtime.CompilerServices;
using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow;

public static partial class ArrowReaderExtensions
{
    /// <summary>Converts one input's rows to an Arrow stream with a fixed schema.</summary>
    public static IArrowArrayStream ToArrowStream(this IRowReader reader, ReaderSource source,
        ArrowOptions? options = null)
    {
        RowReaderExtensions.ValidateSource(reader, source, useAsync: false, single: true);
        int batchSize = SourceBatchSize(options);
        return FlatFileArrowStream.Open(reader.ToDbDataReader(source), batchSize, validateLayout: true);
    }

    public static IArrowArrayStream ToArrowStream(this IRowReader reader, ArrowOptions? options = null)
        => reader.ToArrowStream(RowReaderExtensions.GetBoundSource(reader), options);

    public static async ValueTask<IArrowArrayStream> ToArrowStreamAsync(this IRowReader reader, ReaderSource source,
        ArrowOptions? options = null, CancellationToken cancellationToken = default)
    {
        RowReaderExtensions.ValidateSource(reader, source, useAsync: true, single: true);
        cancellationToken.ThrowIfCancellationRequested();
        int batchSize = SourceBatchSize(options);
        var rows = await reader.ToDbDataReaderAsync(source, cancellationToken).ConfigureAwait(false);
        return await FlatFileArrowStream.OpenAsync(rows, batchSize, cancellationToken,
            validateLayout: true).ConfigureAwait(false);
    }

    public static ValueTask<IArrowArrayStream> ToArrowStreamAsync(this IRowReader reader, ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        => reader.ToArrowStreamAsync(RowReaderExtensions.GetBoundSource(reader), options, cancellationToken);

    /// <summary>Enumerates Arrow batches from rows with a stable layout across the source.</summary>
    public static IEnumerable<RecordBatch> ToArrowBatches(this IRowReader reader, ReaderSource source,
        ArrowOptions? options = null)
    {
        RowReaderExtensions.ValidateSource(reader, source, useAsync: false);
        int batchSize = SourceBatchSize(options);
        return Read();

        IEnumerable<RecordBatch> Read()
        {
            using var stream = FlatFileArrowStream.Open(reader.ToDbDataReader(source), batchSize, validateLayout: true);
            while (stream.ReadNextRecordBatch() is { } batch)
                yield return batch;
        }
    }

    public static IEnumerable<RecordBatch> ToArrowBatches(this IRowReader reader, ArrowOptions? options = null)
        => reader.ToArrowBatches(RowReaderExtensions.GetBoundSource(reader), options);

    public static async IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(this IRowReader reader, ReaderSource source,
        ArrowOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        RowReaderExtensions.ValidateSource(reader, source, useAsync: true);
        cancellationToken.ThrowIfCancellationRequested();
        int batchSize = SourceBatchSize(options);
        var rows = await reader.ToDbDataReaderAsync(source, cancellationToken).ConfigureAwait(false);
        using var stream = await FlatFileArrowStream.OpenAsync(rows, batchSize, cancellationToken,
            validateLayout: true).ConfigureAwait(false);
        while (await stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false) is { } batch)
            yield return batch;
    }

    public static IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(this IRowReader reader, ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        => reader.ToArrowBatchesAsync(RowReaderExtensions.GetBoundSource(reader), options, cancellationToken);
}
