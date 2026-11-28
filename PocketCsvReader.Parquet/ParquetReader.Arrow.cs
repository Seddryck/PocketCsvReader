using Apache.Arrow;
using ParquetSharp.Arrow;
using ParquetSharp.IO;

namespace PocketCsvReader.Parquet;

public sealed partial class ParquetReader
{
    /// <summary>
    /// Reads a Parquet file as Arrow record batches of at most <paramref name="batchSize"/> rows.
    /// </summary>
    /// <remarks>The file opens on enumeration. The caller owns and must dispose each batch.</remarks>
    public IEnumerable<RecordBatch> ToArrowBatches(string filename, int batchSize = 65_536)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ReadArrowBatches(filename, null, batchSize, leaveOpen: false);
    }

    /// <summary>
    /// Reads a complete Parquet file from a readable, seekable stream as Arrow record batches.
    /// </summary>
    /// <remarks>
    /// The caller owns and must dispose each batch. Once enumeration starts, disposing the enumerator
    /// closes the input unless <paramref name="leaveOpen"/> is true.
    /// </remarks>
    public IEnumerable<RecordBatch> ToArrowBatches(Stream stream, int batchSize = 65_536, bool leaveOpen = false)
    {
        ValidateStream(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ReadArrowBatches(null, stream, batchSize, leaveOpen);
    }

    private static IEnumerable<RecordBatch> ReadArrowBatches(
        string? filename, Stream? stream, int batchSize, bool leaveOpen)
    {
        using var properties = ArrowReaderProperties.GetDefault();
        properties.BatchSize = batchSize;
        properties.PreBuffer = false;

        using var file = stream is null ? null : new ManagedRandomAccessFile(stream, leaveOpen);
        using var reader = file is null
            ? new FileReader(filename!, arrowProperties: properties)
            : new FileReader(file, arrowProperties: properties);
        using var batches = reader.GetRecordBatchReader();

        // ParquetSharp imports a synchronous Arrow C stream through this ValueTask API.
        while (batches.ReadNextRecordBatchAsync().GetAwaiter().GetResult() is { } batch)
            yield return batch;
    }
}
