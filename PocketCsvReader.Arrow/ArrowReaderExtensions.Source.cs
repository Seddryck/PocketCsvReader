using System.Data;
using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow;

public static partial class ArrowReaderExtensions
{
    public static IArrowArrayStream ToArrowStream<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ReaderSource source, ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = SourceBatchSize(options);
        return FlatFileArrowStream.Open(reader.OpenSource(source, false, default).GetAwaiter().GetResult(), batchSize);
    }

    public static IArrowArrayStream ToArrowStream<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => reader.ToArrowStream(reader.BoundSource, options);

    public static async ValueTask<IArrowArrayStream> ToArrowStreamAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ReaderSource source, ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = SourceBatchSize(options);
        var rows = await reader.OpenSource(source, true, cancellationToken).ConfigureAwait(false);
        return await FlatFileArrowStream.OpenAsync(rows, batchSize, cancellationToken).ConfigureAwait(false);
    }

    public static ValueTask<IArrowArrayStream> ToArrowStreamAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => reader.ToArrowStreamAsync(reader.BoundSource, options, cancellationToken);

    public static IEnumerable<RecordBatch> ToArrowBatches<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ReaderSource source, ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = SourceBatchSize(options);
        return ArrowSourceOperations.Batches(source, reader.GetType().Name, reader.AllowsText,
            (input, _, token) => new(FlatFileArrowStream.Open(
                reader.OpenSource(input, false, token).GetAwaiter().GetResult(), batchSize)));
    }

    public static IEnumerable<RecordBatch> ToArrowBatches<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => reader.ToArrowBatches(reader.BoundSource, options);

    public static IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ReaderSource source, ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = SourceBatchSize(options);
        return ArrowSourceOperations.BatchesAsync(source, reader.GetType().Name, reader.AllowsText, Open, cancellationToken);

        async ValueTask<IArrowArrayStream> Open(ReaderSource.Input input, bool useAsync, CancellationToken token)
        {
            var rows = await reader.OpenSource(input, useAsync, token).ConfigureAwait(false);
            return await FlatFileArrowStream.OpenAsync(rows, batchSize, token).ConfigureAwait(false);
        }
    }

    public static IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> reader, ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => reader.ToArrowBatchesAsync(reader.BoundSource, options, cancellationToken);

    private static int SourceBatchSize(ArrowOptions? options)
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ValidateBatchSize(batchSize);
        return batchSize;
    }
}
