using System.Collections;
using System.Data;
using System.Data.Common;
using ParquetSharp;

namespace PocketCsvReader.Parquet;

/// <summary>
/// Reads typed Parquet scalar columns and buffers the selected columns of one row group at a time.
/// </summary>
public sealed class ParquetDataReader : DbDataReader
{
#if NET9_0_OR_GREATER
    private readonly System.Threading.Lock _gate = new();
#else
    private readonly object _gate = new();
#endif
    private readonly ParquetFileReader _file;
    private readonly AsyncParquetInput? _asyncInput;
    private readonly Stream? _ownedInput;
    private readonly ColumnInfo[] _columns;
    private readonly int _rowGroupCount;
    private readonly bool _hasRows;
    private Array[]? _values;
    private int _nextRowGroup;
    private int _rowIndex = -1;
    private int _rowCount;
    private bool _closed;

    internal ParquetDataReader(ParquetFileReader file, IReadOnlyList<string>? columns,
        AsyncParquetInput? asyncInput = null, Stream? ownedInput = null, CancellationToken cancellationToken = default)
    {
        _file = file;
        _asyncInput = asyncInput;
        _ownedInput = ownedInput;
        try
        {
            var metadata = file.FileMetaData;
            _rowGroupCount = metadata.NumRowGroups;
            _hasRows = metadata.NumRows > 0;

            _columns = SelectColumns(metadata.Schema, file.LogicalTypeFactory, columns);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public override int FieldCount => _columns.Length;

    public override bool HasRows => !IsClosed && _hasRows;

    public override bool IsClosed => _closed;

    public override int Depth => 0;

    public override int RecordsAffected => -1;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool Read()
    {
        lock (_gate)
            return ReadCore();
    }

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        if (_asyncInput is null)
            return await base.ReadAsync(cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            EnsureOpen();
            cancellationToken.ThrowIfCancellationRequested();
            if (_values is not null && _rowIndex + 1 < _rowCount)
            {
                _rowIndex++;
                return true;
            }
        }

        return await Task.Run(() => ReadWithAsyncInput(cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private bool ReadWithAsyncInput(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            EnsureOpen();
            cancellationToken.ThrowIfCancellationRequested();
            _asyncInput!.CancellationToken = cancellationToken;
            try
            {
                var hasRow = ReadCore();
                cancellationToken.ThrowIfCancellationRequested();
                return hasRow;
            }
            catch
            {
                CloseCore();
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            finally
            {
                _asyncInput.CancellationToken = default;
            }
        }
    }

    private bool ReadCore()
    {
        EnsureOpen();
        if (_values is not null && _rowIndex + 1 < _rowCount)
        {
            _rowIndex++;
            return true;
        }

        _values = null;
        _rowIndex = -1;
        while (_nextRowGroup < _rowGroupCount)
        {
            using var group = _file.RowGroup(_nextRowGroup);
            var rowCount = checked((int)group.MetaData.NumRows);
            if (rowCount == 0)
            {
                _nextRowGroup++;
                continue;
            }

            var values = new Array[FieldCount];
            var visitor = new ReadColumn(rowCount);
            for (var ordinal = 0; ordinal < FieldCount; ordinal++)
            {
                using var reader = group.Column(_columns[ordinal].SourceOrdinal).LogicalReader(useNesting: false);
                values[ordinal] = reader.Apply(visitor);
            }

            _values = values;
            _rowCount = rowCount;
            _rowIndex = 0;
            _nextRowGroup++;
            return true;
        }

        return false;
    }

    public override bool NextResult()
    {
        EnsureOpen();
        _values = null;
        _rowIndex = -1;
        _nextRowGroup = _rowGroupCount;
        return false;
    }

    public override void Close()
    {
        lock (_gate)
            CloseCore();
    }

    private void CloseCore()
    {
        if (IsClosed)
            return;
        _closed = true;
        _values = null;
        using var input = _ownedInput;
        _file.Dispose();
    }

    public override string GetName(int ordinal) => GetColumn(ordinal).Name;

    public override Type GetFieldType(int ordinal) => GetColumn(ordinal).FieldType;

    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var ordinal = Array.FindIndex(_columns, column => column.Name == name);
        return ordinal >= 0 ? ordinal : throw new IndexOutOfRangeException($"Unknown Parquet column '{name}'.");
    }

    public override DataTable GetSchemaTable()
    {
        EnsureOpen();
        var schema = new DataTable("SchemaTable");
        schema.Columns.Add(SchemaTableColumn.ColumnName, typeof(string));
        schema.Columns.Add(SchemaTableColumn.ColumnOrdinal, typeof(int));
        schema.Columns.Add(SchemaTableColumn.DataType, typeof(Type));
        schema.Columns.Add(SchemaTableColumn.AllowDBNull, typeof(bool));
        schema.Columns.Add(SchemaTableColumn.ColumnSize, typeof(int));
        for (var ordinal = 0; ordinal < FieldCount; ordinal++)
        {
            var column = _columns[ordinal];
            schema.Rows.Add(column.Name, ordinal, column.FieldType, column.AllowNull, -1);
        }
        return schema;
    }

    public override object GetValue(int ordinal)
    {
        GetColumn(ordinal);
        EnsureOpen();
        var values = _values ?? throw new InvalidOperationException("The reader is not positioned on a row.");
        return values[ordinal].GetValue(_rowIndex) ?? DBNull.Value;
    }

    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = Math.Min(values.Length, FieldCount);
        for (var ordinal = 0; ordinal < count; ordinal++)
            values[ordinal] = GetValue(ordinal);
        return count;
    }

    public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;

    public override bool GetBoolean(int ordinal) => GetFieldValue<bool>(ordinal);

    public override byte GetByte(int ordinal) => GetFieldValue<byte>(ordinal);

    public override char GetChar(int ordinal) => GetFieldValue<char>(ordinal);

    public override DateTime GetDateTime(int ordinal) => GetFieldValue<DateTime>(ordinal);

    public override decimal GetDecimal(int ordinal) => GetFieldValue<decimal>(ordinal);

    public override double GetDouble(int ordinal) => GetFieldValue<double>(ordinal);

    public override float GetFloat(int ordinal) => GetFieldValue<float>(ordinal);

    public override Guid GetGuid(int ordinal) => GetFieldValue<Guid>(ordinal);

    public override short GetInt16(int ordinal) => GetFieldValue<short>(ordinal);

    public override int GetInt32(int ordinal) => GetFieldValue<int>(ordinal);

    public override long GetInt64(int ordinal) => GetFieldValue<long>(ordinal);

    public override string GetString(int ordinal) => GetFieldValue<string>(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
        => Copy(GetFieldValue<byte[]>(ordinal), dataOffset, buffer, bufferOffset, length);

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
        => Copy(GetString(ordinal).AsSpan(), dataOffset, buffer, bufferOffset, length);

    public override IEnumerator GetEnumerator() => new DbEnumerator(this);

    private static long Copy<T>(ReadOnlySpan<T> source, long dataOffset, T[]? buffer, int bufferOffset, int length)
    {
        if (buffer is null)
            return source.Length;

        ArgumentOutOfRangeException.ThrowIfNegative(dataOffset);
        var destination = buffer.AsSpan(bufferOffset, length);
        if (dataOffset >= source.Length)
            return 0;
        var count = Math.Min(source.Length - (int)dataOffset, destination.Length);
        source.Slice((int)dataOffset, count).CopyTo(destination);
        return count;
    }

    private static ColumnInfo[] SelectColumns(SchemaDescriptor schema, LogicalTypeFactory typeFactory, IReadOnlyList<string>? columns)
    {
        var fileNames = new string[schema.NumColumns];
        var fileOrdinals = ReadColumnNames(schema, fileNames, skipRepeated: columns is not null);
        var selected = columns?.ToArray() ?? fileNames;
        if (selected.Length == 0)
            throw new ArgumentException("Select at least one column.", nameof(columns));

        var selectedNames = new HashSet<string>(StringComparer.Ordinal);
        var result = new ColumnInfo[selected.Length];
        for (var index = 0; index < result.Length; index++)
        {
            var name = selected[index];
            if (name is null || !fileOrdinals.TryGetValue(name, out var sourceOrdinal))
                throw new ArgumentException($"Unknown Parquet column '{name}'.", nameof(columns));
            if (!selectedNames.Add(name))
                throw new ArgumentException($"Column '{name}' was selected more than once.", nameof(columns));

            var descriptor = schema.Column(sourceOrdinal);
            result[index] = DescribeColumn(descriptor, typeFactory, sourceOrdinal, name);
        }

        return result;
    }

    internal static SchemaResult DescribeSchema(ParquetFileReader file)
    {
        var schema = file.FileMetaData.Schema;
        var fields = new List<Configuration.FieldDescriptor>();
        var diagnostics = new List<InferenceDiagnostic>();
        for (var index = 0; index < schema.NumColumns; index++)
        {
            var descriptor = schema.Column(index);
            var name = GetColumnPath(descriptor);
            if (descriptor.MaxRepetitionLevel != 0)
            {
                diagnostics.Add(new("schema.unsupported-column",
                    $"Parquet field '{name}' requires the Arrow reader.",
                    InferenceDiagnosticSeverity.Warning));
                continue;
            }

            try
            {
                var column = DescribeColumn(descriptor, file.LogicalTypeFactory, index, name);
                fields.Add(new(column.FieldType, column.Name, IsNullable: column.AllowNull));
            }
            catch (NotSupportedException exception)
            {
                diagnostics.Add(new("schema.unsupported-column", exception.Message, InferenceDiagnosticSeverity.Warning));
            }
        }
        return new(fields, diagnostics);
    }

    private static ColumnInfo DescribeColumn(ColumnDescriptor descriptor, LogicalTypeFactory typeFactory, int ordinal, string name)
    {
        var (_, logicalType) = typeFactory.GetSystemTypes(descriptor, null);
        return new(ordinal, name, Nullable.GetUnderlyingType(logicalType) ?? logicalType,
            descriptor.MaxDefinitionLevel != 0);
    }

    private static Dictionary<string, int> ReadColumnNames(SchemaDescriptor schema, string[] fileNames, bool skipRepeated)
    {
        var fileOrdinals = new Dictionary<string, int>(fileNames.Length, StringComparer.Ordinal);
        for (var index = 0; index < fileNames.Length; index++)
        {
            var descriptor = schema.Column(index);
            if (descriptor.MaxRepetitionLevel != 0)
            {
                if (skipRepeated)
                    continue;
                throw new NotSupportedException($"Parquet field '{GetColumnPath(descriptor)}' requires the Arrow reader.");
            }

            var name = GetColumnPath(descriptor);
            if (!fileOrdinals.TryAdd(name, index))
                throw new NotSupportedException($"Duplicate Parquet column name '{name}'.");
            fileNames[index] = name;
        }

        return fileOrdinals;
    }

    private static string GetColumnPath(ColumnDescriptor descriptor)
    {
        using var path = descriptor.Path;
        return path.ToDotString();
    }

    private ColumnInfo GetColumn(int ordinal)
        => (uint)ordinal < (uint)FieldCount ? _columns[ordinal] : throw new IndexOutOfRangeException();

    private void EnsureOpen() => ObjectDisposedException.ThrowIf(IsClosed, this);

    private sealed record ColumnInfo(int SourceOrdinal, string Name, Type FieldType, bool AllowNull);

    private sealed class ReadColumn(int rowCount) : ILogicalColumnReaderVisitor<Array>
    {
        public Array OnLogicalColumnReader<T>(LogicalColumnReader<T> columnReader) => columnReader.ReadAll(rowCount);
    }
}
