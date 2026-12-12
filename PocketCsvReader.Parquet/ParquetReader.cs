using ParquetSharp;

namespace PocketCsvReader.Parquet;

/// <summary>
/// Opens Parquet files as Arrow record batches or ADO.NET data readers.
/// </summary>
public sealed partial class ParquetReader
{
    /// <summary>
    /// Opens a file. When supplied, column names are matched exactly and determine the output order.
    /// Use dot-separated paths such as <c>Address.Zip</c> for scalar fields inside structs.
    /// </summary>
    [Obsolete(LegacyReaderOverloads.File)]
    public ParquetDataReader ToDataReader(string filename, IReadOnlyList<string>? columns = null)
        => new(new ParquetFileReader(filename), columns);

    /// <summary>
    /// Opens a readable, seekable stream containing a complete Parquet file.
    /// When supplied, column names are matched exactly and determine the output order.
    /// Use dot-separated paths such as <c>Address.Zip</c> for scalar fields inside structs.
    /// </summary>
    [Obsolete(LegacyReaderOverloads.StreamWithPolicy)]
    public ParquetDataReader ToDataReader(Stream stream, IReadOnlyList<string>? columns = null, bool leaveOpen = false)
        => OpenDataReader(stream, columns, leaveOpen);

    private ParquetDataReader OpenDataReader(Stream stream, IReadOnlyList<string>? columns, bool leaveOpen = false)
    {
        ValidateStream(stream);
        return new ParquetDataReader(new ParquetFileReader(stream, leaveOpen), columns);
    }

    /// <summary>Describes the supported scalar columns from the file footer.</summary>
    public SchemaResult ReadSchema(string filename)
    {
        using var file = new ParquetFileReader(filename);
        return ParquetDataReader.DescribeSchema(file);
    }

    /// <summary>Describes the supported scalar columns of a readable, seekable stream.</summary>
    public SchemaResult ReadSchema(Stream stream, bool leaveOpen = false)
    {
        ValidateStream(stream);
        using var file = new ParquetFileReader(stream, leaveOpen);
        return ParquetDataReader.DescribeSchema(file);
    }

    private static void ValidateStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanSeek)
            throw new ArgumentException("Parquet input must be readable and seekable.", nameof(stream));
    }
}
