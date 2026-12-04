using System.Data;
using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow;

internal sealed class FlatFileArrowStream : IArrowArrayStream
{
    private readonly IDataReader _reader;
    private readonly IAsyncDataReader? _asyncReader;
    private readonly CsvBatchDataReader? _csvBatchReader;
    private readonly ArrowBatchLayout _layout;
    private readonly int _batchSize;
    private bool _hasPendingRow;
    private bool _finished;
    private bool _disposed;
    private int _readInProgress;

    private FlatFileArrowStream(IDataReader reader, int batchSize, bool hasRow)
    {
        _reader = reader;
        _asyncReader = reader as IAsyncDataReader;
        _csvBatchReader = reader as CsvBatchDataReader;
        _batchSize = batchSize;
        _hasPendingRow = hasRow;
        _finished = !hasRow;
        // CSV binds its output fields when it reads the header, even when there
        // is no current data record from which to get FieldCount.
        _layout = hasRow
            ? ArrowBatchLayout.Create(CurrentRecord)
            : ArrowBatchLayout.Create(reader, (reader as CsvDataReader)?.Fields?.Length ?? 0);
    }

    public Schema Schema => _layout.Schema;

    private IDataRecord CurrentRecord => (IDataRecord?)_csvBatchReader?.CurrentCsvRow ?? _reader;

    public static IArrowArrayStream Open(IDataReader reader, int batchSize)
    {
        try
        {
            return new FlatFileArrowStream(reader, batchSize, reader.Read());
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    public static async ValueTask<IArrowArrayStream> OpenAsync(
        IDataReader reader, int batchSize, CancellationToken cancellationToken)
    {
        if (reader is not IAsyncDataReader asyncReader)
        {
            reader.Dispose();
            throw new NotSupportedException(
                $"{reader.GetType().Name} must implement {nameof(IAsyncDataReader)} for asynchronous Arrow opening.");
        }

        try
        {
            var hasRow = await asyncReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new FlatFileArrowStream(reader, batchSize, hasRow);
        }
        catch
        {
            await asyncReader.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _readInProgress, 1, 0) != 0)
            throw new InvalidOperationException("Concurrent Arrow batch reads are not supported.");

        try
        {
            if (_finished)
                return null;

            var batch = _layout.CreateBatch();
            while (batch.Length < _batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_hasPendingRow && !await ReadRowAsync(cancellationToken).ConfigureAwait(false))
                {
                    _finished = true;
                    break;
                }

                batch.Append(CurrentRecord);
                _hasPendingRow = false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return batch.Length == 0 ? null : batch.Build();
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Volatile.Write(ref _readInProgress, 0);
        }
    }

    private ValueTask<bool> ReadRowAsync(CancellationToken cancellationToken)
        => _asyncReader is null ? ValueTask.FromResult(_reader.Read()) : new(_asyncReader.ReadAsync(cancellationToken));

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _reader.Dispose();
    }
}
