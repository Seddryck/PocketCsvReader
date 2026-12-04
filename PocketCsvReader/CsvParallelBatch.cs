using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace PocketCsvReader;

internal readonly record struct CsvBatchInput(
    Func<CancellationToken, ValueTask<Stream>>? Open, string? FileName = null, Stream? Stream = null);

// Append consumes a borrowed cursor. Flush transfers ownership of the completed payload.
internal interface ICsvWorkerBatchBuilder
{
    bool Append(CsvDataReader row, CsvRowSource source);
    IDisposable? Flush();
}

internal sealed class CsvParallelBatch : IAsyncDisposable
{
    private const int FirstBatchRows = 64;
    private const int LaterBatchRows = 128;
    private readonly CsvProfile _profile;
    private readonly IEnumerator<CsvBatchInput> _inputs;
    private readonly bool _ownsUnopenedStreams;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopToken;
    private readonly SemaphoreSlim _slots;
    private readonly Channel<Channel<IDisposable>>? _ordered;
    private readonly Channel<IDisposable>? _ready;
    private readonly CsvDataReader _cursor;
    private readonly Utf8FieldBuffer _decoder = new();
    private readonly object _lifecycle = new();
    private Func<CsvDataReader, ICsvWorkerBatchBuilder>? _buildOnWorker;
    private Task? _workers;
    private Task? _cleanup;
    private Task? _cancellation;
    private ExceptionDispatchInfo? _failure;
    private Channel<IDisposable>? _nextOrdered;
    private RowBatch? _currentBatch;
    private int _nextRow;
    private bool _ended;
    private long _bufferedStorage;
    private long _peakBufferedStorage;

    internal long PeakBufferedStorage => Interlocked.Read(ref _peakBufferedStorage);

    public CsvParallelBatch(IEnumerable<CsvBatchInput> inputs, CsvProfile profile, bool ownsUnopenedStreams)
    {
        _profile = profile.ForBatchInput();
        _inputs = inputs.GetEnumerator();
        _ownsUnopenedStreams = ownsUnopenedStreams;
        _stopToken = _stop.Token;
        _slots = new SemaphoreSlim(profile.BatchParallelism);
        _cursor = new CsvDataReader(Stream.Null, profile, leaveOpen: true);
        if (profile.PreserveBatchInputOrder)
            _ordered = CreateQueue<Channel<IDisposable>>(profile.BatchParallelism, singleWriter: true);
        else
            _ready = CreateQueue<IDisposable>(Math.Min(profile.BatchParallelism, 32), singleWriter: false);
    }

    public CsvDataReader? Current => CurrentSource is not null ? _cursor : null;
    public CsvRowSource? CurrentSource { get; private set; }

    internal bool TrySetWorkerOutput(Func<CsvDataReader, ICsvWorkerBatchBuilder> build)
    {
        if (!_profile.BuildBatchesOnWorkers)
            return false;

        // Keep delivery-order operations and user callbacks on the consumer.
        if (_profile.RowNumber is not null || _profile.Skip != 0 || _profile.Take is not null
            || _profile.Filters.Count != 0 || _profile.Parsers is not null
            || _profile.ParserOptimizations.PoolString is not null
            || _profile.Schema is not { ComputedFields.Length: 0 } schema
            || schema.Fields.Any(field => field.Parse is not null || field.SpanParse is not null))
            return false;

        // Projection fixes the output width, including for short records. With
        // repeated headers, bind both the projection and types by name so that
        // each worker produces the same schema even if source columns move.
        if (_profile.Projection is not { } projection
            || (_profile.Dialect.Header && _profile.Dialect.HeaderRepeat
                && (!projection.UsesNames || !schema.IsMatchingByName)))
            return false;

        _buildOnWorker = build;
        return true;
    }

    internal async ValueTask<IDisposable?> ReadOutputAsync(bool useAsync, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var registration = token.UnsafeRegister(static state => _ = ((CsvParallelBatch)state!).StopAsync(), this);
            lock (_lifecycle)
            {
                if (_ended)
                    return null;
                _workers ??= StartWorkers(useAsync);
            }

            var batch = await ReadBatchAsync().ConfigureAwait(false);
            if (batch is not null)
            {
                if (!token.IsCancellationRequested && !_stopToken.IsCancellationRequested)
                    return batch;
                batch.Dispose();
            }

            await DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _failure?.Throw();
            return null;
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _failure?.Throw();
            throw;
        }
    }

    public async ValueTask<bool> ReadAsync(bool useAsync, CancellationToken token)
    {
        try
        {
            using var registration = token.UnsafeRegister(static state => _ = ((CsvParallelBatch)state!).StopAsync(), this);
            bool windowComplete;
            lock (_lifecycle)
            {
                if (_ended)
                    return false;
                CurrentSource = null;
                windowComplete = _cursor.Window?.IsComplete == true;
                if (!windowComplete)
                {
                    _workers ??= StartWorkers(useAsync);
                    if (AdvanceBuffered(token))
                        return true;
                }
            }

            if (windowComplete)
            {
                await DisposeAsync().ConfigureAwait(false);
                return false;
            }

            while (true)
            {
                var next = (RowBatch?)await ReadBatchAsync().ConfigureAwait(false);
                if (next is null)
                {
                    await DisposeAsync().ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    _failure?.Throw();
                    return false;
                }

                lock (_lifecycle)
                {
                    if (_ended)
                    {
                        ReturnBatch(next);
                        return false;
                    }

                    _currentBatch = next;
                    _nextRow = 0;
                    if (AdvanceBuffered(token))
                        return true;
                }
            }
        }
        catch (OperationCanceledException) when (_ended && !token.IsCancellationRequested && _failure is null)
        {
            return false;
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            _failure?.Throw();
            throw;
        }
    }

    // The lifecycle lock protects the cursor and its borrowed batch from disposal.
    private bool AdvanceBuffered(CancellationToken token)
    {
        _stopToken.ThrowIfCancellationRequested();
        if (_currentBatch is not { } batch)
            return false;

        while (_nextRow < batch.Count)
        {
            var row = batch.Rows[_nextRow++];
            if (_cursor.LoadBatchRow(row, batch.Headers, batch.Storage, _decoder))
            {
                CurrentSource = row.Source;
                return true;
            }
            token.ThrowIfCancellationRequested();
            _stopToken.ThrowIfCancellationRequested();
        }

        _cursor.ClearBatchRow();
        _currentBatch = null;
        ReturnBatch(batch);
        return false;
    }

    private async ValueTask<IDisposable?> ReadBatchAsync()
    {
        if (_ready is { } ready)
            return await TakeAsync(ready.Reader).ConfigureAwait(false);

        while (true)
        {
            var current = _nextOrdered;
            if (current is null)
            {
                current = await TakeAsync(_ordered!.Reader).ConfigureAwait(false);
                if (current is null)
                    return null;

                lock (_lifecycle)
                {
                    if (!_ended)
                    {
                        _nextOrdered = current;
                        continue;
                    }
                }

                // This channel left the ordered queue while shutdown was starting.
                // Wait for its producer before draining the batches it still owns.
                try { await DisposeAsync().ConfigureAwait(false); }
                finally { Drain(current.Reader); }
                return null;
            }

            if (await TakeAsync(current.Reader).ConfigureAwait(false) is { } batch)
                return batch;

            lock (_lifecycle)
                _nextOrdered = null;
            _slots.Release();
        }
    }

    private async ValueTask<T?> TakeAsync<T>(ChannelReader<T> reader)
        where T : class
    {
        _stopToken.ThrowIfCancellationRequested();
        if (reader.TryRead(out var ready))
            return ready;

        while (await reader.WaitToReadAsync(_stopToken).ConfigureAwait(false))
        {
            _stopToken.ThrowIfCancellationRequested();
            if (reader.TryRead(out var item))
                return item;
        }
        return null;
    }

    // Capture the I/O mode only when starting the workers.
    private Task StartWorkers(bool useAsync) => Task.Run(() => RunAsync(useAsync));

    private async Task RunAsync(bool useAsync)
    {
        var active = new List<Task>();
        var firstSchema = new TaskCompletionSource<string[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            string[]? firstHeaders = null;
            for (var index = 0; ; index++)
            {
                await _slots.WaitAsync(_stopToken).ConfigureAwait(false);
                _stopToken.ThrowIfCancellationRequested();
                if (!_inputs.MoveNext())
                    break;
                var input = _inputs.Current;
                var inputIndex = index;
                var output = _ready ?? CreateQueue<IDisposable>(1, singleWriter: true);
                // The semaphore reserves a slot until its ordered output is drained.
                _ordered?.Writer.TryWrite(output);

                var inherited = index != 0 && _profile.Dialect.Header && !_profile.Dialect.HeaderRepeat
                    ? firstHeaders : null;
                var schema = index == 0 ? firstSchema : null;
                active.RemoveAll(static task => task.IsCompleted);
                active.Add(Task.Run(() => RunInputAsync(input, inputIndex, inherited, schema, output.Writer, useAsync)));

                if (schema is not null)
                    firstHeaders = await schema.Task.WaitAsync(_stopToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stopToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Fail(new IOException("Could not enumerate CSV batch inputs.", exception));
        }
        finally
        {
            _ordered?.Writer.TryComplete();
            await Task.WhenAll(active).ConfigureAwait(false);
            try { await ReleaseInputsAsync().ConfigureAwait(false); }
            catch (Exception exception) { Fail(exception); }
            _ready?.Writer.TryComplete();
        }
    }

    private async Task RunInputAsync(CsvBatchInput input, int index, string[]? inherited,
        TaskCompletionSource<string[]?>? schema, ChannelWriter<IDisposable> output, bool useAsync)
    {
        var owned = new OwnedInput();
        RowBatch? batch = null;
        try
        {
            // An eager stream has already transferred into this worker even if it was cancelled before starting.
            owned.Stream = input.Stream;
            _stopToken.ThrowIfCancellationRequested();
            if (owned.Stream is null)
            {
                var open = input.Open ?? throw new InvalidOperationException("A stream factory is null.");
                owned.Stream = await open(_stopToken).ConfigureAwait(false);
            }
            var stream = owned.Stream ?? throw new InvalidOperationException("A stream factory returned null.");
            if (!stream.CanRead)
                throw new InvalidOperationException("A stream factory returned an unreadable stream.");

            using var interrupt = useAsync ? default : _stopToken.UnsafeRegister(static state =>
                ((OwnedInput)state!).Interrupt(), owned);

            _stopToken.ThrowIfCancellationRequested();
            var reader = new CsvDataReader(stream, _profile, leaveOpen: true);
            try
            {
                await reader.PrepareBatchInputAsync(inherited, useAsync, _stopToken, copyRows: _buildOnWorker is null).ConfigureAwait(false);
                if (schema is not null && reader.SourceHeaders is { } headers)
                {
                    schema.TrySetResult(headers);
                    schema = null;
                }

                ICsvWorkerBatchBuilder? workerBatch = null;
                int rowLimit = FirstBatchRows;
                while (!_stopToken.IsCancellationRequested && (useAsync
                    ? await reader.ReadBatchInputAsync(_stopToken).ConfigureAwait(false)
                    : reader.ReadBatchInput()))
                {
                    var sourceHeaders = reader.SourceHeaders!;
                    if (schema is not null)
                    {
                        schema.TrySetResult(sourceHeaders);
                        schema = null;
                    }

                    if (_buildOnWorker is { } build)
                    {
                        reader.ActivateWorkerRow();
                        IDisposable? complete;
                        try
                        {
                            workerBatch ??= build(reader);
                            complete = workerBatch.Append(reader, reader.GetBatchSource(index, input.FileName))
                                ? workerBatch.Flush() : null;
                        }
                        catch (Exception exception)
                        {
                            Fail(exception);
                            return;
                        }

                        if (complete is not null)
                            await PublishAsync(output, complete).ConfigureAwait(false);
                        continue;
                    }

                    batch ??= new RowBatch(sourceHeaders, rowLimit);
                    batch.Add(reader.CopyBatchInput(batch.Storage, index, input.FileName));
                    if (batch.Count == rowLimit || batch.StorageBytes >= CsvBatchStorage.StorageLimit)
                    {
                        var ready = batch;
                        batch = null;
                        await PublishAsync(output, ready).ConfigureAwait(false);
                        rowLimit = LaterBatchRows;
                    }
                }

                schema?.TrySetResult(reader.SourceHeaders);
                if (workerBatch is not null && !_stopToken.IsCancellationRequested)
                {
                    IDisposable? complete;
                    try { complete = workerBatch.Flush(); }
                    catch (Exception exception) { Fail(exception); return; }

                    if (complete is not null)
                        await PublishAsync(output, complete).ConfigureAwait(false);
                }
                if (batch is { } tail)
                {
                    batch = null;
                    await PublishAsync(output, tail).ConfigureAwait(false);
                }
            }
            finally
            {
                if (useAsync)
                    await reader.DisposeAsync().ConfigureAwait(false);
                else
                    reader.Dispose();
            }
        }
        catch (Exception exception)
        {
            ReportInputFailure(exception, index, input.FileName);
        }
        finally
        {
            batch?.Dispose();
            try { await owned.ReleaseAsync(useAsync).ConfigureAwait(false); }
            catch (Exception exception) { ReportInputFailure(exception, index, input.FileName); }
            if (_ordered is null)
                _slots.Release();
            else
                output.TryComplete();
        }
    }

    private void ReportInputFailure(Exception exception, int index, string? filename)
    {
        if (_stopToken.IsCancellationRequested)
            return;

        var source = filename is { } name ? $"'{name}' (input {index})" : $"input {index}";
        Fail(new IOException($"Failed to read CSV batch source {source}.", exception));
    }

    private async ValueTask PublishAsync(ChannelWriter<IDisposable> output, IDisposable batch)
    {
        // Include complete row batches waiting to publish, queued, or being delivered.
        if (batch is RowBatch rows)
        {
            long bytes = Interlocked.Add(ref _bufferedStorage, rows.StorageBytes);
            long peak = Interlocked.Read(ref _peakBufferedStorage);
            while (bytes > peak)
            {
                long previous = Interlocked.CompareExchange(ref _peakBufferedStorage, bytes, peak);
                if (previous == peak)
                    break;
                peak = previous;
            }
        }
        try
        {
            await output.WriteAsync(batch, _stopToken).ConfigureAwait(false);
        }
        catch
        {
            ReturnBatch(batch);
            throw;
        }
    }

    private async ValueTask ReleaseInputsAsync()
    {
        using var inputs = _inputs;
        if (_ownsUnopenedStreams)
        {
            ExceptionDispatchInfo? failure = null;
            while (inputs.MoveNext())
            {
                try
                {
                    if (inputs.Current.Stream is { } stream)
                        await stream.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception) { failure ??= ExceptionDispatchInfo.Capture(exception); }
            }
            failure?.Throw();
        }
    }

    private void Fail(Exception exception)
    {
        Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(exception), null);
        _ = StopAsync();
    }

    private Task StopAsync()
    {
        lock (_lifecycle)
            return _cancellation ??= _stop.CancelAsync();
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle)
        {
            return new(_cleanup ??= FinishAsync());
        }
    }

    private async Task FinishAsync()
    {
        _ended = true;
        var cancellation = StopAsync();
        try
        {
            var workers = _workers ?? ReleaseInputsAsync().AsTask();
            await Task.WhenAll(cancellation, workers).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifecycle)
            {
                CurrentSource = null;
                _cursor.ClearBatchRow();
                if (_currentBatch is { } batch)
                {
                    _currentBatch = null;
                    ReturnBatch(batch);
                }
                _cursor.Dispose();
                _decoder.Dispose();
            }
            if (_nextOrdered is { } next)
                Drain(next.Reader);
            if (_ordered is { } ordered)
            {
                while (ordered.Reader.TryRead(out var pending))
                    Drain(pending.Reader);
            }
            if (_ready is { } ready)
                Drain(ready.Reader);
            _stop.Dispose();
        }
    }

    private void Drain(ChannelReader<IDisposable> reader)
    {
        while (reader.TryRead(out var batch))
            ReturnBatch(batch);
    }

    private void ReturnBatch(IDisposable batch)
    {
        if (batch is RowBatch rows)
            Interlocked.Add(ref _bufferedStorage, -rows.StorageBytes);
        batch.Dispose();
    }

    private static Channel<T> CreateQueue<T>(int capacity, bool singleWriter) =>
        Channel.CreateBounded<T>(new BoundedChannelOptions(capacity) { SingleWriter = singleWriter });

    private sealed class RowBatch(string[] headers, int capacity) : IDisposable
    {
        public string[] Headers { get; } = headers;
        public CsvParallelRow[] Rows { get; } = ArrayPool<CsvParallelRow>.Shared.Rent(capacity);
        public CsvBatchStorage Storage { get; } = new();
        public int Count { get; private set; }
        public long StorageBytes => (capacity * Unsafe.SizeOf<CsvParallelRow>()) + Storage.UsedBytes;

        public void Add(CsvParallelRow row) => Rows[Count++] = row;

        public void Dispose()
        {
            Storage.Dispose();
            ArrayPool<CsvParallelRow>.Shared.Return(Rows, clearArray: true);
        }
    }

    private sealed class OwnedInput
    {
        public Stream? Stream;

        public void Interrupt()
        {
            try { Interlocked.Exchange(ref Stream, null)?.Dispose(); }
            catch (Exception) { /* The worker observes the interrupted read. */ }
        }

        public async ValueTask ReleaseAsync(bool useAsync)
        {
            if (Interlocked.Exchange(ref Stream, null) is not { } stream)
                return;
            if (useAsync)
                await stream.DisposeAsync().ConfigureAwait(false);
            else
                stream.Dispose();
        }
    }
}
