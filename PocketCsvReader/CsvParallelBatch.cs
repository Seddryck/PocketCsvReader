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
    private Func<CsvDataReader, int, ICsvWorkerBatchBuilder>? _buildOnWorker;
    private TaskCompletionSource<LayoutProbe?>? _workerLayout;
    private Channel<IDisposable>? _firstWorkerOutput;
    private bool _firstWorkerOutputRead;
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

    internal bool TrySetWorkerOutput(Func<CsvDataReader, int, ICsvWorkerBatchBuilder> build)
    {
        if (!_profile.BuildBatchesOnWorkers || HasDeliveryOrderOperations()
            || _profile.Schema is not { ComputedFields.Length: 0 } schema
            || HasUserParsers(schema) || !HasStableOutputLayout(schema))
            return false;

        // A shared header guarantees the names and type bindings. The first
        // delivered row still determines the unprojected output width.
        if (_profile.Projection is null)
            _workerLayout = new(TaskCreationOptions.RunContinuationsAsynchronously);

        _buildOnWorker = build;
        return true;
    }

    private bool HasStableOutputLayout(Configuration.SchemaDescriptor schema)
        => _profile.Projection is { } projection
            ? !HasRepeatedHeaders || (projection.UsesNames && schema.IsMatchingByName)
            : _profile.Dialect.Header && !HasRepeatedHeaders;

    private bool HasRepeatedHeaders => _profile.Dialect.Header && _profile.Dialect.HeaderRepeat;

    private bool HasDeliveryOrderOperations()
        => _profile.RowNumber is not null || _profile.Skip != 0 || _profile.Take is not null || _profile.Filters.Count != 0;

    private bool HasUserParsers(Configuration.SchemaDescriptor schema)
        => _profile.Parsers is not null || _profile.ParserOptimizations.PoolString is not null
            || schema.Fields.Any(field => field.Parse is not null || field.SpanParse is not null);

    internal async ValueTask<bool> ConfirmWorkerOutputAsync(bool useAsync, CancellationToken token)
    {
        if (_workerLayout is not { } decision)
            return true;

        var probe = (LayoutProbe?)await ReadOutputAsync(useAsync, token, probeOnly: true).ConfigureAwait(false);
        if (probe is not { CanBuild: true })
        {
            decision.TrySetResult(null);
            return false;
        }

        // Deliver the winning worker's first chunk first, including with unordered input.
        _firstWorkerOutput = probe.FirstOutput = CreateQueue<IDisposable>(1, singleWriter: true);
        decision.TrySetResult(probe);
        return true;
    }

    internal async ValueTask<IDisposable?> ReadOutputAsync(bool useAsync, CancellationToken token,
        bool probeOnly = false)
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

            var batch = await ReadWorkerPayloadAsync(probeOnly).ConfigureAwait(false);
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
                var next = (RowBatch?)await ReadPayloadAsync().ConfigureAwait(false);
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

    private async ValueTask<IDisposable?> ReadWorkerPayloadAsync(bool probeOnly)
    {
        if (probeOnly)
            return await ReadBatchAsync().ConfigureAwait(false);

        if (!_firstWorkerOutputRead && _firstWorkerOutput is { } first)
        {
            _firstWorkerOutputRead = true;
            return await TakeAsync(first.Reader).ConfigureAwait(false);
        }

        return await ReadPayloadAsync().ConfigureAwait(false);
    }

    private async ValueTask<IDisposable?> ReadPayloadAsync()
    {
        IDisposable? payload;
        do
        {
            payload = await ReadBatchAsync().ConfigureAwait(false);
        }
        while (payload is LayoutProbe);
        return payload;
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
        var owned = new OwnedInput { Stream = input.Stream };
        try
        {
            var stream = await OpenInputAsync(input, owned).ConfigureAwait(false);
            using var interrupt = useAsync ? default : _stopToken.UnsafeRegister(static state =>
                ((OwnedInput)state!).Interrupt(), owned);

            _stopToken.ThrowIfCancellationRequested();
            await ProcessInputAsync(stream, new(index, input.FileName), inherited, schema, output, useAsync)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            ReportInputFailure(exception, index, input.FileName);
        }
        finally
        {
            try { await owned.ReleaseAsync(useAsync).ConfigureAwait(false); }
            catch (Exception exception) { ReportInputFailure(exception, index, input.FileName); }
            if (_ordered is null)
                _slots.Release();
            else
                output.TryComplete();
        }
    }

    private async ValueTask<Stream> OpenInputAsync(CsvBatchInput input, OwnedInput owned)
    {
        _stopToken.ThrowIfCancellationRequested();
        if (owned.Stream is null)
        {
            var open = input.Open ?? throw new InvalidOperationException("A stream factory is null.");
            owned.Stream = await open(_stopToken).ConfigureAwait(false);
        }

        var stream = owned.Stream ?? throw new InvalidOperationException("A stream factory returned null.");
        if (!stream.CanRead)
            throw new InvalidOperationException("A stream factory returned an unreadable stream.");
        return stream;
    }

    private async Task ProcessInputAsync(Stream stream, InputLocation input, string[]? inherited,
        TaskCompletionSource<string[]?>? schema, ChannelWriter<IDisposable> output, bool useAsync)
    {
        var reader = new CsvDataReader(stream, _profile, leaveOpen: true);
        try
        {
            await reader.PrepareBatchInputAsync(inherited, useAsync, _stopToken, copyRows: _buildOnWorker is null)
                .ConfigureAwait(false);
            var headers = reader.SourceHeaders;
            if (headers is not null)
                schema?.TrySetResult(headers);

            bool hasRow = await ReadInputRowAsync(reader, useAsync).ConfigureAwait(false);
            schema?.TrySetResult(reader.SourceHeaders);
            if (hasRow)
            {
                bool hasSharedHeader = headers is { Length: > 0 } && (input.Index == 0 || inherited is { Length: > 0 });
                await ProcessRowsAsync(reader, input, output, useAsync, hasSharedHeader).ConfigureAwait(false);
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

    private async Task ProcessRowsAsync(CsvDataReader reader, InputLocation input, ChannelWriter<IDisposable> output,
        bool useAsync, bool hasSharedHeader)
    {
        if (_buildOnWorker is { } build)
        {
            var (enabled, first) = await ChooseWorkerLayoutAsync(reader, output, hasSharedHeader).ConfigureAwait(false);
            if (enabled)
            {
                await BuildWorkerBatchesAsync(reader, input, output, useAsync, build, first).ConfigureAwait(false);
                return;
            }
        }

        await CopyRowBatchesAsync(reader, input, output, useAsync).ConfigureAwait(false);
    }

    private async ValueTask<(bool Enabled, Channel<IDisposable>? First)> ChooseWorkerLayoutAsync(
        CsvDataReader reader, ChannelWriter<IDisposable> output, bool hasSharedHeader)
    {
        if (_workerLayout is not { } decision)
            return (true, null);

        LayoutProbe? probe = null;
        if (!decision.Task.IsCompleted)
        {
            probe = new(hasSharedHeader && reader.FieldCount == reader.SourceHeaders!.Length);
            await PublishAsync(output, probe).ConfigureAwait(false);
        }

        var chosen = await decision.Task.WaitAsync(_stopToken).ConfigureAwait(false);
        return (chosen is not null, ReferenceEquals(probe, chosen) ? chosen?.FirstOutput : null);
    }

    private async Task BuildWorkerBatchesAsync(CsvDataReader reader, InputLocation input,
        ChannelWriter<IDisposable> output, bool useAsync, Func<CsvDataReader, int, ICsvWorkerBatchBuilder> build,
        Channel<IDisposable>? first)
    {
        int width = _workerLayout is null ? reader.FieldCount : reader.SourceHeaders!.Length;
        ICsvWorkerBatchBuilder? builder = null;
        do
        {
            reader.ActivateWorkerRow();
            IDisposable? complete;
            try
            {
                builder ??= build(reader, width);
                complete = builder.Append(reader, reader.GetBatchSource(input.Index, input.FileName))
                    ? builder.Flush() : null;
            }
            catch (Exception exception)
            {
                Fail(exception);
                return;
            }

            if (complete is not null)
            {
                await PublishAsync(first?.Writer ?? output, complete).ConfigureAwait(false);
                first = null;
            }
        }
        while (await ReadInputRowAsync(reader, useAsync).ConfigureAwait(false));

        if (!_stopToken.IsCancellationRequested)
            await FlushWorkerBatchAsync(builder, first?.Writer ?? output).ConfigureAwait(false);
    }

    private async ValueTask FlushWorkerBatchAsync(ICsvWorkerBatchBuilder builder, ChannelWriter<IDisposable> output)
    {
        IDisposable? complete;
        try { complete = builder.Flush(); }
        catch (Exception exception) { Fail(exception); return; }

        if (complete is not null)
            await PublishAsync(output, complete).ConfigureAwait(false);
    }

    private async Task CopyRowBatchesAsync(CsvDataReader reader, InputLocation input, ChannelWriter<IDisposable> output, bool useAsync)
    {
        RowBatch? batch = null;
        int rowLimit = FirstBatchRows;
        try
        {
            do
            {
                batch ??= new RowBatch(reader.SourceHeaders!, rowLimit);
                batch.Add(reader.CopyBatchInput(batch.Storage, input.Index, input.FileName));
                if (batch.Count == rowLimit || batch.StorageBytes >= CsvBatchStorage.StorageLimit)
                {
                    var ready = batch;
                    batch = null;
                    await PublishAsync(output, ready).ConfigureAwait(false);
                    rowLimit = LaterBatchRows;
                }
            }
            while (await ReadInputRowAsync(reader, useAsync).ConfigureAwait(false));

            if (batch is { } tail)
            {
                batch = null;
                await PublishAsync(output, tail).ConfigureAwait(false);
            }
        }
        finally
        {
            batch?.Dispose();
        }
    }

    private ValueTask<bool> ReadInputRowAsync(CsvDataReader reader, bool useAsync)
        => _stopToken.IsCancellationRequested ? ValueTask.FromResult(false)
            : useAsync ? reader.ReadBatchInputAsync(_stopToken) : ValueTask.FromResult(reader.ReadBatchInput());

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
            if (_firstWorkerOutput is { } first)
                Drain(first.Reader);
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

    private readonly record struct InputLocation(int Index, string? FileName);

    private sealed class LayoutProbe(bool canBuild) : IDisposable
    {
        public bool CanBuild { get; } = canBuild;
        public Channel<IDisposable>? FirstOutput { get; set; }
        public void Dispose() { }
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
