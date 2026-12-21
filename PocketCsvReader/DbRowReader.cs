using System.Data.Common;

namespace PocketCsvReader;

/// <summary>Shares typed object mapping for readers that expose a concrete database reader.</summary>
/// <typeparam name="TDataReader">The concrete cursor returned by the reader's opening methods.</typeparam>
public abstract class DbRowReader<TDataReader> : IRowReader
    where TDataReader : DbDataReader
{
    /// <summary>Opens a cursor of type <typeparamref name="TDataReader"/> over the source.</summary>
    public abstract DbDataReader ToDbDataReader(ReaderSource source);

    /// <summary>Asynchronously opens a cursor of type <typeparamref name="TDataReader"/> over the source.</summary>
    public virtual ValueTask<DbDataReader> ToDbDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(ToDbDataReader(source));
    }

    /// <summary>Lazily maps each row using the concrete data reader, or uses positional constructor mapping.</summary>
    /// <remarks>The callback runs sequentially and must not retain the current reader.</remarks>
    public IEnumerable<T> To<T>(ReaderSource source, Func<TDataReader, T>? mapper = null)
        => RowReaderExtensions.MapRows(this, source, AdaptMapper(mapper));

    /// <summary>Asynchronously reads records and maps each row using the concrete data reader.</summary>
    /// <remarks>A null mapper uses positional constructor mapping. The synchronous callback must not retain the current reader.</remarks>
    public IAsyncEnumerable<T> ToAsync<T>(ReaderSource source, Func<TDataReader, T>? mapper = null,
        CancellationToken cancellationToken = default)
        => RowReaderExtensions.MapRowsAsync(this, source, AdaptMapper(mapper), cancellationToken);

    private static Func<DbDataReader, T> AdaptMapper<T>(Func<TDataReader, T>? mapper)
        => mapper is null ? RowConstructor<T>.Map : rows => mapper((TDataReader)rows);
}
