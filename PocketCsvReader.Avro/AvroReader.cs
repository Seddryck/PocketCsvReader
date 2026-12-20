using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;
using System.Runtime.CompilerServices;

namespace PocketCsvReader.Avro;

/// <summary>Opens Avro Object Container Files as Arrow batches or flat ADO.NET rows.</summary>
public sealed partial class AvroReader : IArrowStreamSource
{
    /// <summary>Exposes logical values as CLR Guid and DateTime and validates CLR decimal limits.</summary>
    /// <value>True to enable Avro-aware CLR representation.</value>
    public bool UseClrLogicalTypes { get; init; }

    private const int DefaultBatchSize = 65_536;
    private const int DataReaderBatchSize = 8_192;

    /// <summary>Opens an Avro file. Optional column names are case-sensitive and determine output order.</summary>
    [Obsolete(LegacyReaderOverloads.File)]
    public AvroDataReader ToDataReader(string filename, IReadOnlyList<string>? columns = null)
        => new(ToArrowStream(filename, DataReaderBatchSize), columns, UseClrLogicalTypes);

    /// <summary>Opens an Avro stream. Optional column names are case-sensitive and determine output order.</summary>
    [Obsolete(LegacyReaderOverloads.StreamWithPolicy)]
    public AvroDataReader ToDataReader(Stream stream, IReadOnlyList<string>? columns = null, bool leaveOpen = false)
        => OpenDataReader(stream, columns, leaveOpen);

    private AvroDataReader OpenDataReader(Stream stream, IReadOnlyList<string>? columns, bool leaveOpen = false)
        => new(ToArrowStream(stream, DataReaderBatchSize, leaveOpen), columns, UseClrLogicalTypes);

    /// <summary>Describes the supported scalar columns using the Avro writer schema.</summary>
    public SchemaResult ReadSchema(string filename)
    {
        using var stream = ToArrowStream(filename);
        return DescribeSchema(stream.Schema);
    }

    /// <summary>Describes the supported scalar columns using the Avro writer schema.</summary>
    public SchemaResult ReadSchema(Stream input, bool leaveOpen = false)
    {
        using var stream = ToArrowStream(input, leaveOpen: leaveOpen);
        return DescribeSchema(stream.Schema);
    }

    private static SchemaResult DescribeSchema(Schema schema)
    {
        var fields = new List<Configuration.FieldDescriptor>();
        var diagnostics = new List<InferenceDiagnostic>();
        foreach (var field in schema.FieldsList)
        {
            try
            {
                fields.Add(new(AvroDataReader.FieldType(field), field.Name, IsNullable: field.IsNullable));
            }
            catch (NotSupportedException exception)
            {
                diagnostics.Add(new("schema.unsupported-column", exception.Message, InferenceDiagnosticSeverity.Warning));
            }
        }
        return new(fields, diagnostics);
    }

    /// <summary>Opens an Arrow stream over an Avro file with up to <paramref name="batchSize"/> rows per batch.</summary>
    /// <remarks>The caller owns the Arrow stream and its batches.</remarks>
    public IArrowArrayStream ToArrowStream(string filename, int batchSize = DefaultBatchSize)
    {
        ValidateFile(filename, batchSize);
        return AvroArrowStream.Open(File.OpenRead(filename), batchSize, leaveOpen: false, asynchronous: false);
    }

    /// <summary>Opens an Arrow stream over a readable Avro input, which may be non-seekable.</summary>
    /// <remarks>The caller owns the Arrow stream and its batches. The Arrow stream owns the input unless leaveOpen is true.</remarks>
    public IArrowArrayStream ToArrowStream(Stream stream, int batchSize = DefaultBatchSize, bool leaveOpen = false)
    {
        ValidateStream(stream, batchSize);
        return AvroArrowStream.Open(stream, batchSize, leaveOpen, asynchronous: false);
    }

    /// <summary>Asynchronously opens an Arrow stream over an Avro file.</summary>
    /// <remarks>The caller owns the Arrow stream and its batches.</remarks>
    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(string filename, int batchSize = DefaultBatchSize,
        CancellationToken cancellationToken = default)
    {
        ValidateFile(filename, batchSize);
        cancellationToken.ThrowIfCancellationRequested();
        return new(Task.Run<IArrowArrayStream>(() => AvroArrowStream.Open(
            new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan),
            batchSize, leaveOpen: false, asynchronous: true, cancellationToken), cancellationToken));
    }

    /// <summary>Opens an Arrow stream using asynchronous input reads.</summary>
    /// <remarks>The caller owns the Arrow stream and its batches. The Arrow stream owns the input unless leaveOpen is true.</remarks>
    public ValueTask<IArrowArrayStream> ToArrowStreamAsync(Stream stream, int batchSize = DefaultBatchSize,
        bool leaveOpen = false, CancellationToken cancellationToken = default)
    {
        ValidateStream(stream, batchSize);
        cancellationToken.ThrowIfCancellationRequested();
        // Open must run to release an owned stream if cancellation races with scheduling.
        return new(Task.Run<IArrowArrayStream>(() =>
            AvroArrowStream.Open(stream, batchSize, leaveOpen, asynchronous: true, cancellationToken),
            CancellationToken.None));
    }

    /// <summary>Enumerates batches from an Avro file. The caller owns each yielded batch.</summary>
    public IEnumerable<RecordBatch> ToArrowBatches(string filename, int batchSize = DefaultBatchSize)
        => ReadBatches(() => ToArrowStream(filename, batchSize));

    /// <summary>Enumerates batches from an Avro stream. The caller owns each yielded batch.</summary>
    public IEnumerable<RecordBatch> ToArrowBatches(Stream stream, int batchSize = DefaultBatchSize, bool leaveOpen = false)
        => ReadBatches(() => ToArrowStream(stream, batchSize, leaveOpen));

    /// <summary>Asynchronously enumerates batches from an Avro file. The caller owns each yielded batch.</summary>
    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(string filename, int batchSize = DefaultBatchSize,
        CancellationToken cancellationToken = default)
        => ReadBatchesAsync(token => ToArrowStreamAsync(filename, batchSize, token), cancellationToken);

    /// <summary>Asynchronously enumerates batches from an Avro stream. The caller owns each yielded batch.</summary>
    public IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync(Stream stream, int batchSize = DefaultBatchSize,
        bool leaveOpen = false, CancellationToken cancellationToken = default)
        => ReadBatchesAsync(token => ToArrowStreamAsync(stream, batchSize, leaveOpen, token), cancellationToken);

    IArrowArrayStream IArrowStreamSource.ToArrowStream(string filename) => ToArrowStream(filename);

    IArrowArrayStream IArrowStreamSource.ToArrowStream(Stream stream) => ToArrowStream(stream);

    ValueTask<IArrowArrayStream> IArrowStreamSource.ToArrowStreamAsync(string filename, CancellationToken cancellationToken)
        => ToArrowStreamAsync(filename, cancellationToken: cancellationToken);

    ValueTask<IArrowArrayStream> IArrowStreamSource.ToArrowStreamAsync(Stream stream, CancellationToken cancellationToken)
        => ToArrowStreamAsync(stream, cancellationToken: cancellationToken);

    private static void ValidateFile(string filename, int batchSize)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
    }

    private static void ValidateStream(Stream stream, int batchSize)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        if (!stream.CanRead)
            throw new ArgumentException("Avro input must be readable.", nameof(stream));
    }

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
