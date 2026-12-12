using System.Data;
using System.Runtime.CompilerServices;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;

namespace PocketCsvReader.Arrow;

/// <summary>
/// Converts records produced by a <see cref="FlatFileReader{TProfile,TDataReader}"/>
/// into bounded Apache Arrow record batches.
/// </summary>
public static partial class ArrowReaderExtensions
{
    /// <summary>Opens a file as an Apache Arrow stream with its schema available immediately.</summary>
    /// <remarks>Disposing the Arrow stream releases the data reader. The caller owns each returned batch.</remarks>
    public static IArrowArrayStream ToArrowStream<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ValidateBatchSize(batchSize);
        return FlatFileArrowStream.Open(source.ToDataReader(filename), batchSize);
    }

    /// <inheritdoc cref="ToArrowStream{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},string,ArrowOptions)"/>
    public static IArrowArrayStream ToArrowStream<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        int batchSize)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowStream(filename, ArrowOptions.WithBatchSize(batchSize));

    /// <summary>Opens an input stream as an Apache Arrow stream with its schema available immediately.</summary>
    /// <remarks>Disposing the Arrow stream follows the data reader's input-ownership behavior. The caller owns each returned batch.</remarks>
    public static IArrowArrayStream ToArrowStream<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stream);
        ValidateBatchSize(batchSize);
        return FlatFileArrowStream.Open(source.ToDataReader(stream), batchSize);
    }

    /// <inheritdoc cref="ToArrowStream{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},Stream,ArrowOptions)"/>
    public static IArrowArrayStream ToArrowStream<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        int batchSize)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowStream(stream, ArrowOptions.WithBatchSize(batchSize));

    /// <summary>Asynchronously opens a file as an Apache Arrow stream with its schema available on return.</summary>
    /// <remarks>Disposing the Arrow stream releases the data reader. The caller owns each returned batch.</remarks>
    public static ValueTask<IArrowArrayStream> ToArrowStreamAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ValidateBatchSize(batchSize);
        cancellationToken.ThrowIfCancellationRequested();
        return FlatFileArrowStream.OpenAsync(source.ToDataReader(filename), batchSize, cancellationToken);
    }

    /// <inheritdoc cref="ToArrowStreamAsync{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},string,ArrowOptions,CancellationToken)"/>
    public static ValueTask<IArrowArrayStream> ToArrowStreamAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        int batchSize,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowStreamAsync(filename, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    /// <summary>Asynchronously opens an input stream as an Apache Arrow stream with its schema available on return.</summary>
    /// <remarks>Disposing the Arrow stream follows the data reader's input-ownership behavior. The caller owns each returned batch.</remarks>
    public static ValueTask<IArrowArrayStream> ToArrowStreamAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stream);
        ValidateBatchSize(batchSize);
        cancellationToken.ThrowIfCancellationRequested();
        return FlatFileArrowStream.OpenAsync(source.ToDataReader(stream), batchSize, cancellationToken);
    }

    /// <inheritdoc cref="ToArrowStreamAsync{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},Stream,ArrowOptions,CancellationToken)"/>
    public static ValueTask<IArrowArrayStream> ToArrowStreamAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        int batchSize,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowStreamAsync(stream, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    /// <summary>Streams a file as Apache Arrow record batches.</summary>
    /// <remarks>
    /// The returned batches own their Arrow buffers. The caller must dispose each batch.
    /// Empty input produces no batches.
    /// </remarks>
    public static IEnumerable<RecordBatch> ToArrowBatches<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ValidateBatchSize(batchSize);
        return Enumerate(source.ToDataReader(filename), batchSize);
    }

    /// <inheritdoc cref="ToArrowBatches{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},string,ArrowOptions)"/>
    public static IEnumerable<RecordBatch> ToArrowBatches<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        int batchSize)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowBatches(filename, ArrowOptions.WithBatchSize(batchSize));

    /// <summary>Streams an input stream as Apache Arrow record batches.</summary>
    /// <remarks>
    /// Enumeration disposes the data reader and, consequently, follows the source reader's
    /// stream-ownership behavior. The caller must dispose every returned batch.
    /// Empty input produces no batches.
    /// </remarks>
    public static IEnumerable<RecordBatch> ToArrowBatches<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        ArrowOptions? options = null)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stream);
        ValidateBatchSize(batchSize);
        return Enumerate(source.ToDataReader(stream), batchSize);
    }

    /// <inheritdoc cref="ToArrowBatches{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},Stream,ArrowOptions)"/>
    public static IEnumerable<RecordBatch> ToArrowBatches<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        int batchSize)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowBatches(stream, ArrowOptions.WithBatchSize(batchSize));

    /// <summary>Asynchronously streams a file as Apache Arrow record batches.</summary>
    /// <remarks>
    /// Input reads are asynchronous. The returned batches own their Arrow buffers and must
    /// be disposed by the caller. Empty input produces no batches.
    /// </remarks>
    public static IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ValidateBatchSize(batchSize);
        return EnumerateAsync(source.ToDataReader(filename), batchSize, cancellationToken);
    }

    /// <inheritdoc cref="ToArrowBatchesAsync{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},string,ArrowOptions,CancellationToken)"/>
    public static IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        string filename,
        int batchSize,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowBatchesAsync(filename, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    /// <summary>Asynchronously streams an input stream as Apache Arrow record batches.</summary>
    /// <remarks>
    /// Input reads are asynchronous. Enumeration disposes the data reader and follows its
    /// stream-ownership behavior. The caller must dispose every returned batch.
    /// Empty input produces no batches.
    /// </remarks>
    public static IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        ArrowOptions? options = null,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
    {
        int batchSize = (options ?? ArrowOptions.Default).BatchSize;
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(stream);
        ValidateBatchSize(batchSize);
        return EnumerateAsync(source.ToDataReader(stream), batchSize, cancellationToken);
    }

    /// <inheritdoc cref="ToArrowBatchesAsync{TProfile,TDataReader}(FlatFileReader{TProfile,TDataReader},Stream,ArrowOptions,CancellationToken)"/>
    public static IAsyncEnumerable<RecordBatch> ToArrowBatchesAsync<TProfile, TDataReader>(
        this FlatFileReader<TProfile, TDataReader> source,
        Stream stream,
        int batchSize,
        CancellationToken cancellationToken = default)
        where TProfile : IProfile
        where TDataReader : IDataReader
        => source.ToArrowBatchesAsync(stream, ArrowOptions.WithBatchSize(batchSize), cancellationToken);

    private static IEnumerable<RecordBatch> Enumerate(IDataReader reader, int batchSize)
    {
        using (reader)
        {
            if (!reader.Read())
                yield break;

            var layout = ArrowBatchLayout.Create(reader);
            do
            {
                var batch = layout.CreateBatch();
                do
                {
                    batch.Append(reader);
                }
                while (batch.Length < batchSize && reader.Read());

                yield return batch.Build();
            }
            while (!reader.IsClosed && reader.Read());
        }
    }

    private static async IAsyncEnumerable<RecordBatch> EnumerateAsync(
        IDataReader reader,
        int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (reader is not IAsyncDataReader asyncReader)
        {
            reader.Dispose();
            throw new NotSupportedException(
                $"{reader.GetType().Name} must implement {nameof(IAsyncDataReader)} for asynchronous Arrow enumeration.");
        }

        await using (asyncReader.ConfigureAwait(false))
        {
            if (!await asyncReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                yield break;

            var layout = ArrowBatchLayout.Create(reader);
            var hasMore = true;
            while (hasMore)
            {
                var batch = layout.CreateBatch();
                do
                {
                    batch.Append(reader);
                    if (batch.Length < batchSize)
                        hasMore = await asyncReader.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                while (hasMore && batch.Length < batchSize);

                yield return batch.Build();

                if (!hasMore)
                    yield break;

                hasMore = await asyncReader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void ValidateBatchSize(int batchSize)
    {
        if (batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "Batch size must be positive.");
    }
}

internal sealed class ArrowBatchLayout
{
    private IReadOnlyList<ArrowColumnDefinition> Columns { get; }
    public Schema Schema { get; }

    private ArrowBatchLayout(IReadOnlyList<ArrowColumnDefinition> columns)
    {
        Columns = columns;
        Schema = new Schema(columns.Select(column => column.Field), null);
    }

    public static ArrowBatchLayout Create(IDataRecord record) => Create(record, record.FieldCount);

    public static ArrowBatchLayout Create(IDataRecord record, int fieldCount)
    {
        var utf8 = record as IUtf8DataRecord;
        var columns = Enumerable.Range(0, fieldCount)
            .Select(index => ArrowColumnDefinition.Create(record.GetName(index), record.GetFieldType(index), index, utf8))
            .ToArray();
        return new ArrowBatchLayout(columns);
    }

    public ArrowBatchBuilder CreateBatch()
        => new(Schema, Columns.Select(column => column.CreateWriter()).ToArray());
}

internal sealed class ArrowBatchBuilder
{
    private Schema Schema { get; }
    private ArrowColumnWriter[] Columns { get; }
    private bool HasUtf8Columns { get; }
    public int Length { get; private set; }

    public ArrowBatchBuilder(Schema schema, ArrowColumnWriter[] columns)
    {
        Schema = schema;
        Columns = columns;
        HasUtf8Columns = columns.Any(column => column.CanAppendUtf8);
    }

    public void Append(IDataRecord record)
    {
        if (HasUtf8Columns)
        {
            foreach (var column in Columns)
                column.AppendPreferUtf8(record);
        }
        else
        {
            foreach (var column in Columns)
                column.Append(record);
        }
        Length++;
    }

    public RecordBatch Build()
        => new(Schema, Columns.Select(column => column.Build()), Length);
}

internal sealed class ArrowColumnWriter
{
    private int Ordinal { get; }
    private Action<IDataRecord, int> AppendValue { get; }
    private Action AppendNull { get; }
    private Func<IArrowArray> BuildArray { get; }
    private Func<int, bool>? TryAppendUtf8 { get; }
    public bool CanAppendUtf8 => TryAppendUtf8 is not null;

    public ArrowColumnWriter(
        int ordinal,
        Action<IDataRecord, int> appendValue,
        Action appendNull,
        Func<IArrowArray> buildArray,
        Func<int, bool>? tryAppendUtf8 = null)
    {
        Ordinal = ordinal;
        AppendValue = appendValue;
        AppendNull = appendNull;
        BuildArray = buildArray;
        TryAppendUtf8 = tryAppendUtf8;
    }

    public void AppendPreferUtf8(IDataRecord record)
    {
        // A successful borrow guarantees a non-null value and avoids a
        // potentially decoding IsDBNull call. Consume it before the next read.
        if (TryAppendUtf8?.Invoke(Ordinal) is not true)
            Append(record);
    }

    public void Append(IDataRecord record)
    {
        if (record.IsDBNull(Ordinal))
            AppendNull();
        else
            AppendValue(record, Ordinal);
    }

    public IArrowArray Build() => BuildArray();
}

internal sealed class ArrowColumnDefinition
{
    public Field Field { get; }
    private Func<ArrowColumnWriter> WriterFactory { get; }

    private ArrowColumnDefinition(Field field, Func<ArrowColumnWriter> writerFactory)
    {
        Field = field;
        WriterFactory = writerFactory;
    }

    public ArrowColumnWriter CreateWriter() => WriterFactory();

    public static ArrowColumnDefinition Create(string name, Type runtimeType, int ordinal, IUtf8DataRecord? utf8)
    {
        var type = Nullable.GetUnderlyingType(runtimeType) ?? runtimeType;
        return CreateNumeric(name, type, ordinal)
            ?? CreateTextOrTemporal(name, type, ordinal, utf8)
            ?? throw new NotSupportedException(
                $"Field '{name}' uses runtime type '{runtimeType.FullName}', which has no Apache Arrow mapping. " +
                "Configure the PocketCsvReader schema with a supported runtime type before enumeration.");
    }

    private static ArrowColumnDefinition? CreateNumeric(string name, Type type, int ordinal)
    {
        if (type == typeof(bool))
        {
            return Define(name, BooleanType.Default, ordinal, () =>
            {
                var builder = new BooleanArray.Builder();
                return Writer(ordinal, (record, index) => builder.Append(record.GetBoolean(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(sbyte))
            return Define(name, Int8Type.Default, ordinal, () => Primitive<sbyte, Int8Array, Int8Array.Builder>(new Int8Array.Builder(), ordinal, record => Convert.ToSByte(record.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture)));
        if (type == typeof(byte))
            return Define(name, UInt8Type.Default, ordinal, () => Primitive<byte, UInt8Array, UInt8Array.Builder>(new UInt8Array.Builder(), ordinal, record => Convert.ToByte(record.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture)));
        if (type == typeof(short))
        {
            return Define(name, Int16Type.Default, ordinal, () =>
            {
                var builder = new Int16Array.Builder();
                return Writer(ordinal, (record, index) => builder.Append(record.GetInt16(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(ushort))
            return Define(name, UInt16Type.Default, ordinal, () => Primitive<ushort, UInt16Array, UInt16Array.Builder>(new UInt16Array.Builder(), ordinal, record => Convert.ToUInt16(record.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture)));
        if (type == typeof(int))
        {
            return Define(name, Int32Type.Default, ordinal, () =>
            {
                var builder = new Int32Array.Builder();
                return Writer(ordinal, (record, index) => builder.Append(record.GetInt32(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(uint))
            return Define(name, UInt32Type.Default, ordinal, () => Primitive<uint, UInt32Array, UInt32Array.Builder>(new UInt32Array.Builder(), ordinal, record => Convert.ToUInt32(record.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture)));
        if (type == typeof(long))
        {
            return Define(name, Int64Type.Default, ordinal, () =>
            {
                var builder = new Int64Array.Builder();
                return Writer(ordinal, (record, index) => builder.Append(record.GetInt64(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(ulong))
            return Define(name, UInt64Type.Default, ordinal, () => Primitive<ulong, UInt64Array, UInt64Array.Builder>(new UInt64Array.Builder(), ordinal, record => Convert.ToUInt64(record.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture)));
        if (type == typeof(float))
        {
            return Define(name, FloatType.Default, ordinal, () =>
            {
                var builder = new FloatArray.Builder();
                return Writer(ordinal, (record, index) => builder.Append(record.GetFloat(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(double))
        {
            return Define(name, DoubleType.Default, ordinal, () =>
            {
                var builder = new DoubleArray.Builder();
                return Writer(ordinal, (record, index) => builder.Append(record.GetDouble(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(decimal))
        {
            var arrowType = new Decimal128Type(38, 18);
            return Define(name, arrowType, ordinal, () =>
            {
                var builder = new Decimal128Array.Builder(arrowType);
                return Writer(ordinal, (record, index) => builder.Append(record.GetDecimal(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        return null;
    }

    private static ArrowColumnDefinition? CreateTextOrTemporal(string name, Type type, int ordinal, IUtf8DataRecord? utf8)
    {
        if (type == typeof(string) || type == typeof(char) || type == typeof(Guid))
        {
            bool canBorrowUtf8 = type == typeof(string) && utf8?.CanGetUtf8Span(ordinal) is true;
            return Define(name, StringType.Default, ordinal, () =>
            {
                var builder = new StringArray.Builder();
                return new ArrowColumnWriter(
                    ordinal,
                    AppendString,
                    () => builder.AppendNull(),
                    () => builder.Build(),
                    canBorrowUtf8 ? TryAppend : null);

                void AppendString(IDataRecord record, int index)
                {
                    var value = record.GetValue(index);
                    builder.Append(value as string ?? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!);
                }

                bool TryAppend(int index)
                {
                    if (!utf8!.TryGetUtf8Span(index, out var value))
                        return false;
                    builder.Append(value);
                    return true;
                }
            });
        }

        if (type == typeof(byte[]))
        {
            return Define(name, BinaryType.Default, ordinal, () =>
            {
                var builder = new BinaryArray.Builder();
                return Writer(ordinal, (record, index) => builder.Append(((byte[])record.GetValue(index)).AsSpan()), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(DateOnly))
        {
            return Define(name, Date32Type.Default, ordinal, () =>
            {
                var builder = new Date32Array.Builder();
                return Writer(ordinal, (record, index) => builder.Append((DateOnly)record.GetValue(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        if (type == typeof(DateTime))
        {
            var arrowType = new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc);
            return Define(name, arrowType, ordinal, () =>
            {
                var builder = new TimestampArray.Builder(arrowType);
                return Writer(ordinal, (record, index) =>
                {
                    var value = record.GetDateTime(index);
                    builder.Append(new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)));
                }, () => builder.AppendNull(), () => builder.Build());
            });
        }
        if (type == typeof(DateTimeOffset))
        {
            var arrowType = new TimestampType(TimeUnit.Microsecond, TimeZoneInfo.Utc);
            return Define(name, arrowType, ordinal, () =>
            {
                var builder = new TimestampArray.Builder(arrowType);
                return Writer(ordinal, (record, index) => builder.Append((DateTimeOffset)record.GetValue(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }
        if (type == typeof(TimeOnly))
        {
            var arrowType = new Time64Type(TimeUnit.Nanosecond);
            return Define(name, arrowType, ordinal, () =>
            {
                var builder = new Time64Array.Builder(arrowType);
                return Writer(ordinal, (record, index) => builder.Append((TimeOnly)record.GetValue(index)), () => builder.AppendNull(), () => builder.Build());
            });
        }

        return null;
    }

    private static ArrowColumnDefinition Define(
        string name,
        IArrowType type,
        int ordinal,
        Func<ArrowColumnWriter> writerFactory)
        => new(new Field(name, type, nullable: true), writerFactory);

    private static ArrowColumnWriter Writer(
        int ordinal,
        Action<IDataRecord, int> appendValue,
        Action appendNull,
        Func<IArrowArray> build)
        => new(ordinal, appendValue, appendNull, build);

    private static ArrowColumnWriter Primitive<T, TArray, TBuilder>(
        TBuilder builder,
        int ordinal,
        Func<IDataRecord, T> read)
        where T : struct
        where TArray : IArrowArray
        where TBuilder : PrimitiveArrayBuilder<T, TArray, TBuilder>
        => Writer(ordinal, (record, _) => builder.Append(read(record)), () => builder.AppendNull(), () => builder.Build());
}
