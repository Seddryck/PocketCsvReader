using Apache.Arrow;
using Apache.Arrow.Ipc;
using ParquetSharp.Arrow;
using ParquetSharp.IO;

namespace PocketCsvReader.Parquet;

internal sealed class ParquetArrowStream(
    IArrowArrayStream batches, FileReader reader, ManagedRandomAccessFile? file, Stream? ownedInput, AsyncParquetInput? asyncInput)
    : IArrowArrayStream
{
#if NET9_0_OR_GREATER
    private readonly System.Threading.Lock _gate = new();
#else
    private readonly object _gate = new();
#endif
    private bool _disposed;
    private bool _readFailed;

    public Schema Schema => batches.Schema;

    public static ParquetArrowStream Open(string filename, int batchSize)
    {
        using var properties = CreateProperties(batchSize);
        var reader = new FileReader(filename, arrowProperties: properties);
        return OpenBatches(reader, null, null, null, CancellationToken.None);
    }

    public static ParquetArrowStream Open(Stream input, int batchSize, bool leaveOpen)
        => OpenInput(input, batchSize, leaveOpen, null, CancellationToken.None);

    public static ValueTask<IArrowArrayStream> OpenAsync(string filename, int batchSize, CancellationToken cancellationToken)
        => RunOpen(() => OpenAsyncInput(
            new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous),
            batchSize, leaveOpen: false, cancellationToken), cancellationToken);

    public static ValueTask<IArrowArrayStream> OpenAsync(Stream input, int batchSize, bool leaveOpen,
        CancellationToken cancellationToken)
        => RunOpen(() => OpenAsyncInput(input, batchSize, leaveOpen, cancellationToken), cancellationToken);

    private static ValueTask<IArrowArrayStream> RunOpen(Func<IArrowArrayStream> open, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The callback must run even if cancellation races with scheduling, so it can release owned input.
        return new ValueTask<IArrowArrayStream>(Task.Run(open, CancellationToken.None));
    }

    private static ParquetArrowStream OpenAsyncInput(Stream input, int batchSize, bool leaveOpen, CancellationToken cancellationToken)
    {
        var asyncInput = new AsyncParquetInput(input) { CancellationToken = cancellationToken };
        return OpenInput(input, batchSize, leaveOpen, asyncInput, cancellationToken);
    }

    private static ParquetArrowStream OpenInput(Stream input, int batchSize, bool leaveOpen,
        AsyncParquetInput? asyncInput, CancellationToken cancellationToken)
    {
        var ownedInput = leaveOpen ? null : input;
        ManagedRandomAccessFile? file = null;
        FileReader reader;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var properties = CreateProperties(batchSize);
            file = new ManagedRandomAccessFile(asyncInput ?? input, leaveOpen: true);
            reader = new FileReader(file, arrowProperties: properties);
        }
        catch
        {
            Release(null, null, file, ownedInput);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }

        return OpenBatches(reader, file, ownedInput, asyncInput, cancellationToken);
    }

    private static ParquetArrowStream OpenBatches(FileReader reader, ManagedRandomAccessFile? file, Stream? ownedInput,
        AsyncParquetInput? asyncInput, CancellationToken cancellationToken)
    {
        IArrowArrayStream? batches = null;
        try
        {
            batches = reader.GetRecordBatchReader();
            cancellationToken.ThrowIfCancellationRequested();
            if (asyncInput is not null)
                asyncInput.CancellationToken = default;
            return new ParquetArrowStream(batches, reader, file, ownedInput, asyncInput);
        }
        catch
        {
            Release(batches, reader, file, ownedInput);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static ArrowReaderProperties CreateProperties(int batchSize)
    {
        var properties = ArrowReaderProperties.GetDefault();
        properties.BatchSize = batchSize;
        properties.PreBuffer = false;
        return properties;
    }

    public ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
        => asyncInput is null
            ? new ValueTask<RecordBatch?>(Read(cancellationToken))
            : new ValueTask<RecordBatch?>(Task.Run(() => Read(cancellationToken), cancellationToken));

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Release(batches, reader, file, ownedInput);
        }
    }

    private RecordBatch? Read(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_readFailed)
                throw new InvalidOperationException("The Parquet Arrow stream cannot continue after a failed read.");

            if (asyncInput is not null)
                asyncInput.CancellationToken = cancellationToken;
            try
            {
                // The imported Arrow C stream invokes the native reader synchronously.
                return batches.ReadNextRecordBatchAsync().GetAwaiter().GetResult();
            }
            catch
            {
                _readFailed = true;
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            finally
            {
                if (asyncInput is not null)
                    asyncInput.CancellationToken = default;
            }
        }
    }

    private static void Release(IArrowArrayStream? batches, FileReader? reader, ManagedRandomAccessFile? file, Stream? ownedInput)
    {
        using var input = ownedInput;
        using var randomAccessFile = file;
        using var fileReader = reader;
        batches?.Dispose();
    }
}
