using Apache.Arrow;
using Apache.Arrow.Arrays;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using System.Collections;
using System.Data;
using System.Data.Common;

namespace PocketCsvReader.Arrow;

/// <summary>Reads typed rows from scalar Arrow columns, keeping one record batch active.</summary>
public class ArrowDataReader : DbDataReader
{
    private readonly IArrowArrayStream _stream;
    private readonly Column[] _columns;
    private RecordBatch? _batch;
    private Utf8StringPool? _strings;
    private int _row = -1;
    private bool? _hasRows;
    private bool _done;
    private bool _closed;

    internal ArrowDataReader(IArrowArrayStream stream, IReadOnlyList<string>? columns = null, Func<Field, Type>? fieldType = null)
    {
        _stream = stream;
        try
        {
            var fields = stream.Schema.FieldsList;
            _columns = new Column[columns?.Count ?? fields.Count];
            for (int i = 0; i < _columns.Length; i++)
            {
                int index = columns is null ? i : stream.Schema.GetFieldIndex(columns[i], StringComparer.Ordinal);
                if (index < 0)
                    throw new ArgumentException($"Unknown Arrow column '{columns![i]}'.", nameof(columns));
                var field = fields[index];
                _columns[i] = new Column(field, index, (fieldType ?? FieldType)(field));
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public override int FieldCount => _columns.Length;

    public override bool HasRows => !_closed && (_hasRows ??= MoveToNextBatchAsync(default).GetAwaiter().GetResult());

    public override bool IsClosed => _closed;

    public override int Depth => 0;

    public override int RecordsAffected => -1;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool Read() => ReadRowAsync(default).GetAwaiter().GetResult();

    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
        => ReadRowAsync(cancellationToken).AsTask();

    private async ValueTask<bool> ReadRowAsync(CancellationToken cancellationToken)
    {
        EnsureOpen();
        cancellationToken.ThrowIfCancellationRequested();
        if ((_batch is null || _row + 1 >= _batch.Length)
            && !await MoveToNextBatchAsync(cancellationToken).ConfigureAwait(false))
            return false;
        _row++;
        return true;
    }

    public override bool NextResult()
    {
        EnsureOpen();
        _done = true;
        _hasRows = false;
        ClearBatch();
        return false;
    }

    public override void Close()
    {
        if (_closed)
            return;
        _closed = true;
        _strings = null;
        try
        {
            ClearBatch();
        }
        finally
        {
            _stream.Dispose();
        }
    }

    public override string GetName(int ordinal) => GetColumn(ordinal).Field.Name;

    public override Type GetFieldType(int ordinal) => GetColumn(ordinal).Type;

    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        for (int i = 0; i < _columns.Length; i++)
        {
            if (_columns[i].Field.Name == name)
                return i;
        }
        throw new IndexOutOfRangeException($"Unknown Arrow column '{name}'.");
    }

    public override DataTable GetSchemaTable()
    {
        EnsureOpen();
        var table = new DataTable("SchemaTable");
        table.Columns.Add(SchemaTableColumn.ColumnName, typeof(string));
        table.Columns.Add(SchemaTableColumn.ColumnOrdinal, typeof(int));
        table.Columns.Add(SchemaTableColumn.DataType, typeof(Type));
        table.Columns.Add(SchemaTableColumn.AllowDBNull, typeof(bool));
        table.Columns.Add(SchemaTableColumn.ColumnSize, typeof(int));
        for (int i = 0; i < FieldCount; i++)
        {
            var column = _columns[i];
            table.Rows.Add(column.Field.Name, i, column.Type, column.Field.IsNullable, -1);
        }
        return table;
    }

    public override object GetValue(int ordinal)
    {
        var array = GetArray(ordinal);
        if (array is StringArray strings)
            return (object?)GetStringValue(strings, ordinal) ?? DBNull.Value;
        if (array.IsNull(_row))
            return DBNull.Value;

        return array switch
        {
            BooleanArray values => values.GetValue(_row)!.Value,
            Int8Array values => values.GetValue(_row)!.Value,
            UInt8Array values => values.GetValue(_row)!.Value,
            Int16Array values => values.GetValue(_row)!.Value,
            UInt16Array values => values.GetValue(_row)!.Value,
            UInt32Array values => values.GetValue(_row)!.Value,
            UInt64Array values => values.GetValue(_row)!.Value,
            HalfFloatArray values => values.GetValue(_row)!.Value,
            DurationArray values => ReadDuration(values),
            Int32Array values => values.GetValue(_row)!.Value,
            Int64Array values => values.GetValue(_row)!.Value,
            FloatArray values => values.GetValue(_row)!.Value,
            DoubleArray values => values.GetValue(_row)!.Value,
            DictionaryArray values => GetEnum(values),
            Date32Array values => values.GetDateTime(_row)!.Value,
            Date64Array values => values.GetDateTime(_row)!.Value,
            TimestampArray values => values.GetTimestamp(_row)!.Value,
            Decimal128Array values => values.GetValue(_row)!.Value,
            Time32Array values => TimeSpan.FromMilliseconds(values.GetMilliSeconds(_row)!.Value),
            Time64Array values => TimeSpan.FromTicks(checked(values.GetMicroSeconds(_row)!.Value * 10)),
            BinaryArray values => values.GetBytes(_row).ToArray(),
            FixedSizeBinaryArray values => values.GetBytes(_row).ToArray(),
            _ => throw new NotSupportedException($"Unsupported Arrow column '{GetName(ordinal)}'."),
        };
    }

    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(FieldCount, values.Length);
        for (int i = 0; i < count; i++)
            values[i] = GetValue(i);
        return count;
    }

    public override bool IsDBNull(int ordinal) => GetArray(ordinal).IsNull(_row);

    public override bool GetBoolean(int ordinal) => Required(GetTypedArray<BooleanArray>(ordinal).GetValue(_row));

    public override int GetInt32(int ordinal) => Required(GetTypedArray<Int32Array>(ordinal).GetValue(_row));

    public override long GetInt64(int ordinal) => Required(GetTypedArray<Int64Array>(ordinal).GetValue(_row));

    public override float GetFloat(int ordinal) => Required(GetTypedArray<FloatArray>(ordinal).GetValue(_row));

    public override double GetDouble(int ordinal) => Required(GetTypedArray<DoubleArray>(ordinal).GetValue(_row));

    public override decimal GetDecimal(int ordinal) => Required(GetTypedArray<Decimal128Array>(ordinal).GetValue(_row));

    public override string GetString(int ordinal)
        => GetArray(ordinal) switch
        {
            StringArray values => GetStringValue(values, ordinal) ?? throw new InvalidCastException("The current Arrow value is null."),
            DictionaryArray values when !values.IsNull(_row) => GetEnum(values),
            _ => throw new InvalidCastException(),
        };

    public override DateTime GetDateTime(int ordinal)
        => GetArray(ordinal) switch
        {
            Date32Array values => Required(values.GetDateTime(_row)),
            Date64Array values => Required(values.GetDateTime(_row)),
            _ => throw new InvalidCastException(),
        };

    public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);

    public override short GetInt16(int ordinal) => (short)GetValue(ordinal);

    public override char GetChar(int ordinal) => (char)GetValue(ordinal);

    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        var array = GetArray(ordinal);
        if (array.IsNull(_row))
            throw new InvalidCastException();

        ReadOnlySpan<byte> bytes = array switch
        {
            StringArray => throw new InvalidCastException(),
            BinaryArray values => values.GetBytes(_row),
            FixedSizeBinaryArray values when values is not Decimal128Array => values.GetBytes(_row),
            _ => throw new InvalidCastException(),
        };
        return Copy(bytes, dataOffset, buffer, bufferOffset, length);
    }

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
        => Copy(GetString(ordinal).AsSpan(), dataOffset, buffer, bufferOffset, length);

    public override IEnumerator GetEnumerator() => new DbEnumerator(this);

    private static T Required<T>(T? value)
        where T : struct
        => value ?? throw new InvalidCastException("The current Arrow value is null.");

    private static long Copy<T>(ReadOnlySpan<T> source, long dataOffset, T[]? buffer, int bufferOffset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataOffset);
        if (buffer is null)
            return source.Length;

        var destination = buffer.AsSpan(bufferOffset, length);
        if (dataOffset >= source.Length)
            return 0;
        int count = Math.Min(source.Length - (int)dataOffset, destination.Length);
        source.Slice((int)dataOffset, count).CopyTo(destination);
        return count;
    }

    private TimeSpan ReadDuration(DurationArray values)
    {
        long value = values.GetValue(_row)!.Value;
        var unit = ((DurationType)values.Data.DataType).Unit;
        return TimeSpan.FromTicks(unit switch
        {
            TimeUnit.Second => checked(value * TimeSpan.TicksPerSecond),
            TimeUnit.Millisecond => checked(value * TimeSpan.TicksPerMillisecond),
            TimeUnit.Microsecond => checked(value * TimeSpan.TicksPerMicrosecond),
            TimeUnit.Nanosecond when value % 100 == 0 => value / 100,
            _ => throw new InvalidDataException("A duration must be representable in whole CLR ticks."),
        });
    }

    private static Type FieldType(Field field)
        => field.DataType switch
        {
            Int8Type => typeof(sbyte),
            UInt8Type => typeof(byte),
            Int16Type => typeof(short),
            UInt16Type => typeof(ushort),
            UInt32Type => typeof(uint),
            UInt64Type => typeof(ulong),
            HalfFloatType => typeof(Half),
            DurationType => typeof(TimeSpan),
            TimestampType { Unit: TimeUnit.Nanosecond } or Time64Type { Unit: TimeUnit.Nanosecond }
                or Decimal128Type { Precision: > 28 } => throw UnsupportedColumn(field),
            _ => ScalarFieldType(field),
        };

    internal static Type ScalarFieldType(Field field)
        => field.DataType switch
        {
            NullType => typeof(object),
            BooleanType => typeof(bool),
            Int32Type => typeof(int),
            Int64Type => typeof(long),
            FloatType => typeof(float),
            DoubleType => typeof(double),
            StringType => typeof(string),
            DictionaryType { IndexType: Int32Type, ValueType: StringType } => typeof(string),
            Date32Type or Date64Type => typeof(DateTime),
            TimestampType => typeof(DateTimeOffset),
            Decimal128Type => typeof(decimal),
            Time32Type or Time64Type => typeof(TimeSpan),
            BinaryType or FixedSizeBinaryType { TypeId: ArrowTypeId.FixedSizedBinary } => typeof(byte[]),
            _ => throw UnsupportedColumn(field),
        };

    private static NotSupportedException UnsupportedColumn(Field field)
        => new($"Arrow column '{field.Name}' has type '{field.DataType.Name}', which is unsupported as a scalar row value. Use the native Arrow output or select supported columns where available.");

    private string? GetStringValue(StringArray values, int ordinal)
    {
        var bytes = values.GetBytes(_row, out var isNull);
        if (isNull)
            return null;
        if (bytes.IsEmpty)
            return string.Empty;

        return (_strings ??= new Utf8StringPool()).GetString(ordinal, bytes);
    }

    private string GetEnum(DictionaryArray values)
        => ((StringArray)values.Dictionary).GetString(((Int32Array)values.Indices).GetValue(_row)!.Value);

    private T GetTypedArray<T>(int ordinal)
        where T : class, IArrowArray
        => GetArray(ordinal) as T ?? throw new InvalidCastException();

    protected int CurrentRow => _row;

    protected IArrowArray GetArray(int ordinal)
    {
        EnsureOpen();
        var column = GetColumn(ordinal);
        if (_row < 0 || _batch is null)
            throw new InvalidOperationException("The reader is not positioned on a row.");
        return _batch.Column(column.Index);
    }

    private Column GetColumn(int ordinal)
        => (uint)ordinal < (uint)_columns.Length ? _columns[ordinal] : throw new IndexOutOfRangeException();

    private void EnsureOpen() => ObjectDisposedException.ThrowIf(_closed, this);

    private void ClearBatch()
    {
        _row = -1;
        _batch?.Dispose();
        _batch = null;
    }

    private async ValueTask<bool> MoveToNextBatchAsync(CancellationToken cancellationToken)
    {
        ClearBatch();
        if (_done)
            return false;

        while (await _stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false) is { } batch)
        {
            if (batch.Length != 0)
            {
                _batch = batch;
                _hasRows = true;
                return true;
            }
            batch.Dispose();
        }
        _done = true;
        _hasRows ??= false;
        return false;
    }

    private readonly record struct Column(Field Field, int Index, Type Type);
}

