using ParquetSharp;

namespace PocketCsvReader.Parquet;

/// <summary>
/// Opens Parquet files as Arrow record batches or flat ADO.NET data readers.
/// </summary>
public sealed partial class ParquetReader
{
    /// <summary>
    /// Opens a file. When supplied, column names are matched exactly and determine the output order.
    /// </summary>
    public ParquetDataReader ToDataReader(string filename, IReadOnlyList<string>? columns = null)
        => new(new ParquetFileReader(filename), columns);

    /// <summary>
    /// Opens a readable, seekable stream containing a complete Parquet file.
    /// When supplied, column names are matched exactly and determine the output order.
    /// </summary>
    public ParquetDataReader ToDataReader(Stream stream, IReadOnlyList<string>? columns = null, bool leaveOpen = false)
    {
        ValidateStream(stream);
        return new ParquetDataReader(new ParquetFileReader(stream, leaveOpen), columns);
    }

    private static void ValidateStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("Parquet input must be readable and seekable.", nameof(stream));
    }
}
