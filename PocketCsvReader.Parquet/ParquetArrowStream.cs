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

    public static ParquetArrowStream Open(string? filename, Stream? input, int batchSize, bool leaveOpen,
        bool asynchronous, CancellationToken cancellationToken = default)
    {
        Stream? ownedInput = leaveOpen ? null : input;
        ManagedRandomAccessFile? file = null;
        FileReader? reader = null;
        IArrowArrayStream? batches = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (asynchronous && input is null)
            {
                ArgumentNullException.ThrowIfNull(filename);
                input = ownedInput = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read,
                    bufferSize: 4096, FileOptions.Asynchronous);
            }

            var asyncInput = asynchronous && input is not null
                ? new AsyncParquetInput(input) { CancellationToken = cancellationToken }
                : null;
            using var properties = ArrowReaderProperties.GetDefault();
            properties.BatchSize = batchSize;
            properties.PreBuffer = false;
            if (input is not null)
                file = new ManagedRandomAccessFile(asyncInput ?? input, leaveOpen: true);
            reader = file is null
                ? new FileReader(filename ?? throw new ArgumentNullException(nameof(filename)), arrowProperties: properties)
                : new FileReader(file, arrowProperties: properties);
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

    public static ValueTask<IArrowArrayStream> OpenAsync(string? filename, Stream? input, int batchSize, bool leaveOpen,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The callback must run even if cancellation races with scheduling, so it can release owned input.
        return new ValueTask<IArrowArrayStream>(Task.Run<IArrowArrayStream>(
            () => Open(filename, input, batchSize, leaveOpen, asynchronous: true, cancellationToken), CancellationToken.None));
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
