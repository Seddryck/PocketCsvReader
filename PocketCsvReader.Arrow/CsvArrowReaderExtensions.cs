using System.Runtime.CompilerServices;

namespace PocketCsvReader.Arrow;

/// <summary>Converts multiple CSV inputs into Arrow batches using the CSV reader's batch configuration.</summary>
public static class CsvArrowReaderExtensions
{
    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader reader, ReaderSource source,
        ArrowOptions? options = null)
    {
        reader.ValidateSource(source, useAsync: false);
        return Read(() => reader.ToDataReader(source), options ?? ArrowOptions.Default);
    }

    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader reader, ArrowOptions? options = null)
        => reader.ToArrowBatches(reader.BoundSource, options);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader reader, ReaderSource source,
        ArrowOptions? options = null, CancellationToken cancellationToken = default)
    {
        reader.ValidateSource(source, useAsync: true);
        return ReadAsync(() => reader.ToDataReader(source), options ?? ArrowOptions.Default, cancellationToken);
    }

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader reader,
        ArrowOptions? options = null, CancellationToken cancellationToken = default)
        => reader.ToArrowBatchesAsync(reader.BoundSource, options, cancellationToken);

    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader source, string[] filenames,
        ArrowOptions? options = null)
        => Read(() => source.ToDataReader(filenames), options ?? ArrowOptions.Default);

    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader source, string[] filenames,
        int batchSize)
        => source.ToArrowBatches(filenames, ArrowOptions.WithBatchSize(batchSize));

    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader source, IEnumerable<Stream> streams,
        ArrowOptions? options = null)
        => Read(() => source.ToDataReader(streams), options ?? ArrowOptions.Default);

    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader source, IEnumerable<Stream> streams,
        int batchSize)
        => source.ToArrowBatches(streams, ArrowOptions.WithBatchSize(batchSize));

    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader source, IEnumerable<Func<Stream>> openers,
        ArrowOptions? options = null)
        => Read(() => source.ToDataReader(openers), options ?? ArrowOptions.Default);

    public static IEnumerable<CsvArrowBatch> ToArrowBatches(this CsvReader source, IEnumerable<Func<Stream>> openers,
        int batchSize)
        => source.ToArrowBatches(openers, ArrowOptions.WithBatchSize(batchSize));

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, string[] filenames,
        ArrowOptions? options = null, CancellationToken cancellationToken = default)
        => ReadAsync(() => source.ToDataReader(filenames), options ?? ArrowOptions.Default, cancellationToken);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, string[] filenames,
        int batchSize, CancellationToken cancellationToken = default)
        => source.ToArrowBatchesAsync(filenames, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, IEnumerable<Stream> streams,
        ArrowOptions? options = null, CancellationToken cancellationToken = default)
        => ReadAsync(() => source.ToDataReader(streams), options ?? ArrowOptions.Default, cancellationToken);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, IEnumerable<Stream> streams,
        int batchSize, CancellationToken cancellationToken = default)
        => source.ToArrowBatchesAsync(streams, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, IEnumerable<Func<Stream>> openers,
        ArrowOptions? options = null, CancellationToken cancellationToken = default)
        => ReadAsync(() => source.ToDataReader(openers), options ?? ArrowOptions.Default, cancellationToken);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, IEnumerable<Func<Stream>> openers,
        int batchSize, CancellationToken cancellationToken = default)
        => source.ToArrowBatchesAsync(openers, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, IEnumerable<Func<CancellationToken, ValueTask<Stream>>> openers,
        ArrowOptions? options = null, CancellationToken cancellationToken = default)
        => ReadAsync(() => source.ToDataReader(openers), options ?? ArrowOptions.Default, cancellationToken);

    public static IAsyncEnumerable<CsvArrowBatch> ToArrowBatchesAsync(this CsvReader source, IEnumerable<Func<CancellationToken, ValueTask<Stream>>> openers,
        int batchSize, CancellationToken cancellationToken = default)
        => source.ToArrowBatchesAsync(openers, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    internal static IEnumerable<CsvArrowBatch> Read(Func<CsvBatchDataReader> open, ArrowOptions options)
    {
        int batchSize = options.BatchSize;
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        using var reader = open();
        if (TryUseWorkerOutput(reader, options) is { } parallel
            && parallel.ConfirmWorkerOutputAsync(useAsync: false, default).AsTask().GetAwaiter().GetResult())
        {
            using var delivery = new CsvWorkerArrowDelivery(parallel, batchSize);
            while (delivery.ReadAsync(useAsync: false, default).AsTask().GetAwaiter().GetResult() is { } batch)
                yield return batch;
            yield break;
        }

        CsvArrowBatchBuilder? builder = null;
        while (reader.Read())
        {
            builder ??= new(reader.CurrentCsvRow!);
            builder.Append(reader.CurrentCsvRow!, reader.CurrentSource!.Value);
            if (builder.Count == batchSize)
                yield return builder.Flush();
        }

        if (builder is { Count: > 0 })
            yield return builder.Flush();
    }

    private static async IAsyncEnumerable<CsvArrowBatch> ReadAsync(Func<CsvBatchDataReader> open, ArrowOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int batchSize = options.BatchSize;
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        cancellationToken.ThrowIfCancellationRequested();
        await using var reader = open();
        if (TryUseWorkerOutput(reader, options) is { } parallel
            && await parallel.ConfirmWorkerOutputAsync(useAsync: true, cancellationToken).ConfigureAwait(false))
        {
            using var delivery = new CsvWorkerArrowDelivery(parallel, batchSize);
            while (await delivery.ReadAsync(useAsync: true, cancellationToken).ConfigureAwait(false) is { } batch)
                yield return batch;
            yield break;
        }

        CsvArrowBatchBuilder? builder = null;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            builder ??= new(reader.CurrentCsvRow!);
            builder.Append(reader.CurrentCsvRow!, reader.CurrentSource!.Value);
            if (builder.Count == batchSize)
                yield return builder.Flush();
        }

        if (builder is { Count: > 0 })
            yield return builder.Flush();
    }

    private static CsvParallelBatch? TryUseWorkerOutput(CsvBatchDataReader reader, ArrowOptions options)
    {
        if (!options.BuildBatchesOnWorkers || reader.ParallelBatch is not { } parallel)
            return null;

        int chunkSize = Math.Min(options.BatchSize, ArrowOptions.Default.BatchSize);
        return parallel.TrySetWorkerOutput((row, width) => new CsvArrowBatchBuilder(row, chunkSize, width)) ? parallel : null;
    }

    private sealed class CsvArrowBatchBuilder(CsvDataReader row, int chunkSize = 0, int? width = null) : ICsvWorkerBatchBuilder
    {
        private readonly ArrowBatchLayout _layout = ArrowBatchLayout.Create(row, width ?? row.FieldCount);
        private readonly List<CsvRowSource> _sources = [];
        private ArrowBatchBuilder? _batch;

        public int Count => _sources.Count;

        public bool Append(CsvDataReader reader, CsvRowSource source)
        {
            _batch ??= _layout.CreateBatch();
            _batch.Append(reader);
            _sources.Add(source);
            return Count == chunkSize;
        }

        IDisposable? ICsvWorkerBatchBuilder.Flush() => Count == 0 ? null : Flush();

        public CsvArrowBatch Flush()
        {
            var sources = _sources.ToArray();
            var batch = _batch!.Build();
            _batch = null;
            _sources.Clear();
            return new(batch, sources);
        }
    }
}
