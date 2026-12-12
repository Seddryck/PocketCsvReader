using System.Data.Common;

namespace PocketCsvReader;

/// <summary>Opens a configured tabular format as a forward-only row reader.</summary>
public interface IRowReader
{
    /// <summary>Opens rows from the supplied source. The caller disposes the returned reader.</summary>
    /// <remarks>Input cardinality and asynchronous I/O depend on the implementation.</remarks>
    DbDataReader ToDbDataReader(ReaderSource source);
}
