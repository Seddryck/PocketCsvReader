using System.Runtime.CompilerServices;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Parquet;

public sealed partial class ParquetReader : IArrowStreamSource
{
    private const int DefaultArrowBatchSize = 65_536;

    /// <summary>Reads Arrow batches from a Parquet file opened on enumeration.</summary>
    /// <remarks>The caller owns and must dispose each batch.</remarks>
    public IEnumerable<RecordBatch> ToArrowBatches(string filename, int batchSize = DefaultArrowBatchSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ReadBatches(() => ParquetArrowStream.Open(filename, null, batchSize, leaveOpen: false, asynchronous: false));
    }

    /// <summary>Reads Arrow batches from a readable, seekable Parquet stream.</summary>
    /// <remarks>The caller owns each batch. Disposing an active enumerator closes the input unless leaveOpen is true.</remarks>
    public IEnumerable<RecordBatch> ToArrowBatches(Stream stream, int batchSize = DefaultArrowBatchSize, bool leaveOpen = false)
    {
        ValidateStream(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ReadBatches(() => ParquetArrowStream.Open(null, stream, batchSize, leaveOpen, asynchronous: false));
    }

    /// <summary>Asynchronously reads Arrow batches from a Parquet file opened on enumeration.</summary>
    /// <remarks>The caller owns and must dispose each batch.</remarks>
    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(
        string filename, int batchSize = DefaultArrowBatchSize, CancellationToken cancellationToken = default)
        => ReadBatchesAsync(token => ToArrowStreamAsync(filename, batchSize, token), cancellationToken);

    /// <summary>Asynchronously reads Arrow batches from a readable, seekable Parquet stream.</summary>
    /// <remarks>The caller owns each batch. Disposing an active enumerator closes the input unless leaveOpen is true.</remarks>
    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(
        Stream stream, int batchSize = DefaultArrowBatchSize, bool leaveOpen = false, CancellationToken cancellationToken = default)
        => ReadBatchesAsync(token => ToArrowStreamAsync(stream, batchSize, leaveOpen, token), cancellationToken);

    /// <summary>Opens an Arrow stream over a Parquet file.</summary>
    /// <remarks>The caller owns the Arrow stream and each batch. The batch size is a maximum row count.</remarks>
    public IArrowArrayStream ToArrowStream(string filename, int batchSize = DefaultArrowBatchSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ParquetArrowStream.Open(filename, null, batchSize, leaveOpen: false, asynchronous: false);
    }

    /// <summary>Opens an Arrow stream over a readable, seekable Parquet stream.</summary>
    /// <remarks>The caller owns the Arrow stream and each batch. Disposing the Arrow stream closes the input unless leaveOpen is true.</remarks>
    public IArrowArrayStream ToArrowStream(Stream stream, int batchSize = DefaultArrowBatchSize, bool leaveOpen = false)
    {
        ValidateStream(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ParquetArrowStream.Open(null, stream, batchSize, leaveOpen, asynchronous: false);
    }

    /// <summary>Asynchronously opens an Arrow stream over a Parquet file.</summary>
    /// <remarks>Native decoding runs on a worker. The caller owns the Arrow stream and each batch.</remarks>
    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(
        string filename, int batchSize = DefaultArrowBatchSize, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ParquetArrowStream.OpenAsync(filename, null, batchSize, leaveOpen: false, cancellationToken);
    }

    /// <summary>Asynchronously opens an Arrow stream over a readable, seekable Parquet stream.</summary>
    /// <remarks>
    /// Native decoding runs on a worker and reads bytes through Stream.ReadAsync.
    /// The caller owns the Arrow stream and each batch. Disposing the Arrow stream closes the input unless leaveOpen is true.
    /// </remarks>
    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(
        Stream stream, int batchSize = DefaultArrowBatchSize, bool leaveOpen = false, CancellationToken cancellationToken = default)
    {
        ValidateStream(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        return ParquetArrowStream.OpenAsync(null, stream, batchSize, leaveOpen, cancellationToken);
    }

    IArrowArrayStream IArrowStreamSource.ToArrowStream(string filename) => ToArrowStream(filename);

    IArrowArrayStream IArrowStreamSource.ToArrowStream(Stream stream) => ToArrowStream(stream);

    ValueTask<IArrowArrayStream> IArrowStreamSource.ToArrowStreamAsync(string filename, CancellationToken cancellationToken)
        => ToArrowStreamAsync(filename, cancellationToken: cancellationToken);

    ValueTask<IArrowArrayStream> IArrowStreamSource.ToArrowStreamAsync(Stream stream, CancellationToken cancellationToken)
        => ToArrowStreamAsync(stream, cancellationToken: cancellationToken);

    private static IEnumerable<RecordBatch> ReadBatches(Func<IArrowArrayStream> open)
    {
        using var stream = open();
        while (stream.ReadNextRecordBatchAsync().GetAwaiter().GetResult() is { } batch)
            yield return batch;
    }

    private static async IAsyncEnumerable<RecordBatch> ReadBatchesAsync(
        Func<CancellationToken, ValueTask<IArrowArrayStream>> open,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stream = await open(cancellationToken).ConfigureAwait(false);
        while (await stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false) is { } batch)
            yield return batch;
    }
}
