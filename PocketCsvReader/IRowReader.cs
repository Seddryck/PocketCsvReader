using System.Data.Common;

namespace PocketCsvReader;

/// <summary>Opens a configured tabular format as a forward-only row reader.</summary>
public interface IRowReader
{
    /// <summary>Opens rows from the supplied source. The caller disposes the returned reader.</summary>
    /// <remarks>Input cardinality and asynchronous I/O depend on the implementation.</remarks>
    DbDataReader ToDbDataReader(ReaderSource source);

    /// <summary>Opens a reader for asynchronous consumption. The caller disposes the returned reader.</summary>
    /// <remarks>The default opens synchronously. Asynchronous row advancement depends on the returned reader.</remarks>
    ValueTask<DbDataReader> ToDbDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(ToDbDataReader(source));
    }
}
