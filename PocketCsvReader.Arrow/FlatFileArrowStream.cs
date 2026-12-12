using System.Data;
using System.Data.Common;
using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow;

internal sealed class FlatFileArrowStream : IArrowArrayStream
{
    private readonly IDataReader _reader;
    private readonly IAsyncDataReader? _asyncReader;
    private readonly DbDataReader? _dbReader;
    private readonly ArrowBatchLayout _layout;
    private readonly (string Name, Type Type)[]? _columns;
    private readonly int _batchSize;
    private bool _hasPendingRow;
    private bool _finished;
    private bool _disposed;
    private int _readInProgress;

    private FlatFileArrowStream(IDataReader reader, int batchSize, bool hasRow, bool validateLayout)
    {
        _reader = reader;
        _asyncReader = reader as IAsyncDataReader;
        _dbReader = reader as DbDataReader;
        _batchSize = batchSize;
        _hasPendingRow = hasRow;
        _finished = !hasRow;
        if (hasRow && validateLayout)
        {
            _columns = new (string Name, Type Type)[reader.FieldCount];
            for (int ordinal = 0; ordinal < _columns.Length; ordinal++)
                _columns[ordinal] = (reader.GetName(ordinal), reader.GetFieldType(ordinal));
        }
        // CSV binds its output fields when it reads the header, even when there
        // is no current data record from which to get FieldCount.
        _layout = hasRow
            ? ArrowBatchLayout.Create(reader)
            : ArrowBatchLayout.Create(reader, reader is CsvDataReader csv ? csv.Fields?.Length ?? 0 : _dbReader?.FieldCount ?? 0);
    }

    public Schema Schema => _layout.Schema;

    public static FlatFileArrowStream Open(IDataReader reader, int batchSize, bool validateLayout = false)
    {
        try
        {
            return new FlatFileArrowStream(reader, batchSize, reader.Read(), validateLayout);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    public static async ValueTask<IArrowArrayStream> OpenAsync(
        IDataReader reader, int batchSize, CancellationToken cancellationToken, bool validateLayout = false)
    {
        if (reader is not IAsyncDataReader && reader is not DbDataReader)
        {
            reader.Dispose();
            throw new NotSupportedException(
                $"{reader.GetType().Name} must implement {nameof(IAsyncDataReader)} for asynchronous Arrow opening.");
        }

        try
        {
            var hasRow = reader is IAsyncDataReader asyncReader
                ? await asyncReader.ReadAsync(cancellationToken).ConfigureAwait(false)
                : await ((DbDataReader)reader).ReadAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new FlatFileArrowStream(reader, batchSize, hasRow, validateLayout);
        }
        catch
        {
            if (reader is IAsyncDataReader asyncReader)
                await asyncReader.DisposeAsync().ConfigureAwait(false);
            else
                await ((DbDataReader)reader).DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
        => ReadNextBatch(useAsync: true, cancellationToken);

    internal RecordBatch? ReadNextRecordBatch()
        => ReadNextBatch(useAsync: false, default).GetAwaiter().GetResult();

    private async ValueTask<RecordBatch?> ReadNextBatch(bool useAsync, CancellationToken cancellationToken)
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
                if (!_hasPendingRow && !(useAsync
                    ? await ReadRowAsync(cancellationToken).ConfigureAwait(false)
                    : _reader.Read()))
                {
                    _finished = true;
                    break;
                }

                if (_columns is { } columns)
                    ValidateLayout(columns);
                batch.Append(_reader);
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

    private void ValidateLayout((string Name, Type Type)[] columns)
    {
        if (_reader.FieldCount != columns.Length)
            throw new InvalidDataException("Arrow output requires the same column count throughout the input.");

        for (int ordinal = 0; ordinal < columns.Length; ordinal++)
        {
            if (columns[ordinal] != (_reader.GetName(ordinal), _reader.GetFieldType(ordinal)))
                throw new InvalidDataException($"Arrow output requires a stable name and type for column {ordinal}.");
        }
    }

    private ValueTask<bool> ReadRowAsync(CancellationToken cancellationToken)
    {
        if (_asyncReader is not null)
            return new(_asyncReader.ReadAsync(cancellationToken));
        return _dbReader is { } dbReader
            ? new(dbReader.ReadAsync(cancellationToken))
            : ValueTask.FromResult(_reader.Read());
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _reader.Dispose();
    }
}
