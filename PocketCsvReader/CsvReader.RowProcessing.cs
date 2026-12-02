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

        var batches = ProcessRowBatches(reader, map, useAsync: false, cancellationToken).GetAsyncEnumerator();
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
            var dispose = batches.DisposeAsync();
            if (!dispose.IsCompletedSuccessfully)
                dispose.AsTask().GetAwaiter().GetResult();
            else
                dispose.GetAwaiter().GetResult();
        }
    }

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
        int batchRows = 64;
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
                        try
                        {
                            while (batch.Count < batchRows && batch.Storage.UsedBytes < CsvBatchStorage.StorageLimit)
                            {
                                token.ThrowIfCancellationRequested();
                                if (!(useAsync ? await source.ReadAsync(token).ConfigureAwait(false) : source.Read()))
                                {
                                    eof = true;
                                    break;
                                }
                                batch.Add(source.CopyAcceptedRow(batch.Storage));
                            }
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            eof = true;
                            sourceError = ExceptionDispatchInfo.Capture(ex);
                        }

                        if (batch.Count == 0)
                            break;

                        var worker = available;
                        available = null;
                        if (worker is null)
                        {
                            worker = new RowWorker<T>(Profile, source.SourceHeaders!, map);
                            workers.Add(worker);
                        }

                        pending.Enqueue((worker, Task.Run(() => worker.Process(batch, token))));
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
            stop.Cancel();
            // The input can be disposed only after every worker has released its batch.
            while (pending.TryDequeue(out var next))
            {
                try { await next.Results.ConfigureAwait(false); }
                catch (Exception) { /* An abandoned batch has no consumer. */ }
            }
            foreach (var worker in workers)
                worker.Dispose();
        }
    }

    private readonly record struct RowWorkResult<T>(T[] Values, int Count, ExceptionDispatchInfo? Error = null);

    private sealed class RowWorkBatch(int capacity) : IDisposable
    {
        private readonly BufferedCsvRow[] _rows = ArrayPool<BufferedCsvRow>.Shared.Rent(capacity);
        public CsvBatchStorage Storage { get; } = new();
        public int Count { get; private set; }

        public void Add(BufferedCsvRow row) => _rows[Count++] = row;
        public BufferedCsvRow GetRow(int index) => _rows[index];

        public void Dispose()
        {
            Storage.Dispose();
            ArrayPool<BufferedCsvRow>.Shared.Return(_rows);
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
                        _cursor.LoadAcceptedRow(batch.GetRow(count), batch.Storage, _decoder);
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
