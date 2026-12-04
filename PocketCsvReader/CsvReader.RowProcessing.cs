using System.Buffers;
using System.Data;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace PocketCsvReader;

public partial class CsvReader
{
    // Filters may cache converted values on the live record. Position tracking
    // also needs the live source. Keep those profiles on the sequential path.
    private bool CanProcessRowsInParallel => Profile.RowParallelism > 1
        && Profile.Filters.Count == 0 && !Profile.TrackPosition;

    /// <summary>Lazily maps records from one CSV stream in source order.</summary>
    /// <remarks>The callback must not retain the current record. With parallel row processing enabled,
    /// callbacks can run concurrently. The caller retains ownership of the stream.</remarks>
    public IEnumerable<T> MapRows<T>(Stream stream, Func<IDataRecord, T> map, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(map);
        return MapStreamRows<T>(stream, map, cancellationToken);
    }

    /// <summary>Asynchronously reads one CSV stream and maps records in source order.</summary>
    /// <remarks>The callback must not retain the current record. With parallel row processing enabled,
    /// callbacks can run concurrently. The caller retains ownership of the stream.</remarks>
    public IAsyncEnumerable<T> MapRowsAsync<T>(Stream stream, Func<IDataRecord, T> map, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(map);
        return MapStreamRowsAsync<T>(stream, map, cancellationToken);
    }

    private IEnumerable<T> MapStreamRows<T>(Stream stream, Func<CsvDataReader, T> map, CancellationToken cancellationToken)
    {
        using var reader = new CsvDataReader(stream, Profile, leaveOpen: true);
        foreach (var value in MapRowsCore(reader, map, cancellationToken))
            yield return value;
    }

    private async IAsyncEnumerable<T> MapStreamRowsAsync<T>(Stream stream, Func<CsvDataReader, T> map,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var reader = new CsvDataReader(stream, Profile, leaveOpen: true);
        await foreach (var value in MapRowsCoreAsync(reader, map, cancellationToken).ConfigureAwait(false))
            yield return value;
    }

    private static Func<CsvDataReader, T> CreateObjectMapper<T>(SpanMapper<T>? spanMapper)
    {
        var mapper = spanMapper ?? new SpanObjectBuilder<T>().Instantiate;
        return reader => reader.MapCurrent(mapper, defaultMapper: spanMapper is null);
    }

    private IEnumerable<T> MapRowsCore<T>(CsvDataReader reader, Func<CsvDataReader, T> map,
        CancellationToken cancellationToken = default)
    {
        if (!CanProcessRowsInParallel)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!reader.Read())
                    yield break;
                yield return map(reader);
            }
        }

        foreach (var value in ReadBatchValues(ProcessRowBatches(reader, map, useAsync: false, cancellationToken), cancellationToken))
            yield return value;
    }

    private static IEnumerable<T> ReadBatchValues<T>(IAsyncEnumerable<RowWorkResult<T>> source,
        CancellationToken cancellationToken)
    {
        var batches = source.GetAsyncEnumerator(cancellationToken);
        try
        {
            while (Wait(batches.MoveNextAsync()))
            {
                var batch = batches.Current;
                for (int i = 0; i < batch.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return batch.Values[i];
                }
            }
        }
        finally
        {
            Wait(batches.DisposeAsync());
        }
    }

    private static void Wait(ValueTask operation) => operation.AsTask().GetAwaiter().GetResult();

    private static T Wait<T>(ValueTask<T> operation) => operation.IsCompletedSuccessfully
        ? operation.Result : operation.AsTask().GetAwaiter().GetResult();

    private async IAsyncEnumerable<T> MapRowsCoreAsync<T>(CsvDataReader reader, Func<CsvDataReader, T> map,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!CanProcessRowsInParallel)
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                yield return map(reader);
            yield break;
        }

        await foreach (var batch in ProcessRowBatches(reader, map, useAsync: true, cancellationToken).ConfigureAwait(false))
        {
            for (int i = 0; i < batch.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return batch.Values[i];
            }
        }
    }

    private async IAsyncEnumerable<RowWorkResult<T>> ProcessRowBatches<T>(CsvDataReader source, Func<CsvDataReader, T> map,
        bool useAsync, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        var pending = new Queue<(RowWorker<T> Worker, Task<RowWorkResult<T>> Results)>();
        var workers = new List<RowWorker<T>>();
        var eof = false;
        ExceptionDispatchInfo? sourceError = null;
        const int firstBatchRows = 64;
        int batchRows = firstBatchRows;
        RowWorker<T>? available = null;
        try
        {
            while (!eof || pending.Count != 0)
            {
                token.ThrowIfCancellationRequested();
                while (!eof && pending.Count < Profile.RowParallelism)
                {
                    var batch = new RowWorkBatch(batchRows);
                    bool transferred = false;
                    try
                    {
                        bool canHandOff = !useAsync && batchRows != firstBatchRows && source.CanHandOffRows;
                        (eof, sourceError) = await FillRowBatch(source, batch, batchRows, canHandOff, useAsync, token)
                            .ConfigureAwait(false);
                        if (batch.Count == 0)
                            break;

                        var worker = available;
                        available = null;
                        if (worker is null)
                        {
                            worker = new RowWorker<T>(Profile, source.SourceHeaders!, map);
                            workers.Add(worker);
                        }

                        // The worker must run to dispose its batch even after cancellation.
                        pending.Enqueue((worker, Task.Run(() => worker.Process(batch, token), CancellationToken.None)));
                        transferred = true;
                    }
                    finally
                    {
                        if (!transferred)
                            batch.Dispose();
                    }
                }

                if (pending.TryDequeue(out var next))
                {
                    var results = await next.Results.ConfigureAwait(false);
                    available = next.Worker;
                    token.ThrowIfCancellationRequested();
                    yield return results;
                    results.Error?.Throw();
                    batchRows = 1024;
                }
            }

            sourceError?.Throw();
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await DrainRowWorkers(pending).ConfigureAwait(false);
            foreach (var worker in workers)
                worker.Dispose();
        }
    }

    private static async ValueTask<(bool Eof, ExceptionDispatchInfo? Error)> FillRowBatch(
        CsvDataReader source, RowWorkBatch batch, int batchRows, bool canHandOff, bool useAsync, CancellationToken token)
    {
        try
        {
            while (batch.Count < batchRows && batch.UsedBytes < CsvBatchStorage.StorageLimit)
            {
                token.ThrowIfCancellationRequested();
                // Keep scanner groups and any copied boundary rows in one mapper batch.
                if (canHandOff && source.TryTakeRowBatch(out int previousRowCount) is { } indexed)
                {
                    batch.Add(indexed, previousRowCount);
                    continue;
                }

                if (!await ReadRow(source, useAsync, token).ConfigureAwait(false))
                    return (true, null);
                batch.Add(source.CopyAcceptedRow(batch.Storage));
            }
            return (false, null);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return (true, ExceptionDispatchInfo.Capture(ex));
        }
    }

    private static ValueTask<bool> ReadRow(CsvDataReader reader, bool useAsync, CancellationToken token)
        => useAsync ? new(reader.ReadAsync(token)) : new(reader.Read());

    private static async Task DrainRowWorkers<T>(Queue<(RowWorker<T> Worker, Task<RowWorkResult<T>> Results)> pending)
    {
        // The input can be disposed only after every worker has released its batch.
        while (pending.TryDequeue(out var next))
        {
            try { await next.Results.ConfigureAwait(false); }
            catch (Exception) { /* An abandoned batch has no consumer. */ }
        }
    }

    private readonly record struct RowWorkResult<T>(T[] Values, int Count, ExceptionDispatchInfo? Error = null);

    private sealed class RowWorkBatch(int capacity) : IDisposable
    {
        private List<(int Start, CsvUtf8Batch Rows, int PreviousRowCount)>? _groups;
        private BufferedCsvRow[]? _copiedRows;
        private CsvBatchStorage? _storage;
        private long _indexedBytes;
        private int _copiedCount;
        private int _nextCopied;
        private int _nextGroup;

        public CsvBatchStorage Storage => _storage ??= new();
        public long UsedBytes => _indexedBytes + (_storage?.UsedBytes ?? 0);
        public int Count { get; private set; }

        public void Add(BufferedCsvRow row)
        {
            var rows = _copiedRows ??= ArrayPool<BufferedCsvRow>.Shared.Rent(capacity);
            rows[_copiedCount++] = row;
            Count++;
        }

        public void Add(CsvUtf8Batch rows, int previousRowCount)
        {
            (_groups ??= new()).Add((Count, rows, previousRowCount));
            Count += rows.Count;
            _indexedBytes += rows.IndexedBytes;
        }

        public void LoadRow(int index, CsvDataReader cursor, Utf8FieldBuffer decoder)
        {
            if (_groups is { } groups && _nextGroup < groups.Count)
            {
                var group = groups[_nextGroup];
                int offset = index - group.Start;
                if (offset >= 0)
                {
                    if (offset + 1 == group.Rows.Count)
                        _nextGroup++;
                    cursor.LoadAcceptedRow(group.Rows.Advance(decoder),
                        group.PreviousRowCount + offset + 1, rowNumber: 0, decoder);
                    return;
                }
            }

            cursor.LoadAcceptedRow(_copiedRows![_nextCopied++], Storage, decoder);
        }

        public void Dispose()
        {
            if (_groups is { } groups)
            {
                foreach (var group in groups)
                    group.Rows.Dispose();
            }

            _storage?.Dispose();
            if (_copiedRows is { } copied)
                ArrayPool<BufferedCsvRow>.Shared.Return(copied);
        }
    }

    private sealed class RowWorker<T> : IDisposable
    {
        private readonly CsvDataReader _cursor;
        private readonly Utf8FieldBuffer _decoder = new();
        private readonly Func<CsvDataReader, T> _map;

        public RowWorker(CsvProfile profile, string[] headers, Func<CsvDataReader, T> map)
        {
            _cursor = new CsvDataReader(Stream.Null, profile, leaveOpen: true);
            _cursor.SetHeaders(headers);
            _map = map;
        }

        public RowWorkResult<T> Process(RowWorkBatch batch, CancellationToken token)
        {
            using (batch)
            {
                var results = new T[batch.Count];
                int count = 0;
                try
                {
                    for (; count < results.Length; count++)
                    {
                        token.ThrowIfCancellationRequested();
                        batch.LoadRow(count, _cursor, _decoder);
                        results[count] = _map(_cursor);
                    }
                    return new(results, count);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    return new(results, count, ExceptionDispatchInfo.Capture(ex));
                }
            }
        }

        public void Dispose()
        {
            _cursor.Dispose();
            _decoder.Dispose();
        }
    }
}
