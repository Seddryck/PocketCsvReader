using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Dynamic;

namespace PocketCsvReader;

internal static class DataReaderMaterializer
{
    public static IEnumerable<dynamic> ToDynamic(IDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        while (reader.Read())
            yield return ReadDynamic(reader);
    }

    internal static ExpandoObject ReadDynamic(IDataRecord reader)
    {
        IDictionary<string, object?> row = new ExpandoObject();
        for (var index = 0; index < reader.FieldCount; index++)
        {
            var name = reader.GetName(index);
            if (!row.TryAdd(name, null))
                throw new DuplicateNameException($"Duplicate field name '{name}' cannot be materialized as a dynamic object.");
        }
        for (var index = 0; index < reader.FieldCount; index++)
            row[reader.GetName(index)] = ReadValue(reader, index);
        return (ExpandoObject)row;
    }

    public static DataTable ToDataTable(IDataReader reader, bool validateLayout = false,
        DataTableColumnTypes columnTypes = DataTableColumnTypes.Text)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var table = new DataTable();
        var useSchema = columnTypes == DataTableColumnTypes.Schema;
        var hasRow = reader.Read();
        if (!hasRow && !(useSchema && reader is DbDataReader))
            return table;

        var fieldCount = reader.FieldCount;
        var hasRowNumber = reader is CsvDataReader { HasRowNumber: true }
            or CsvBatchDataReader { HasRowNumber: true };
        for (var index = 0; index < fieldCount; index++)
        {
            Type type = useSchema ? ColumnType(reader, index)
                : hasRowNumber && index == 0 ? typeof(int) : typeof(string);
            table.Columns.Add(reader.GetName(index), type);
        }

        if (hasRow)
            AddRows(table, reader, hasRowNumber, useSchema, validateLayout);
        return table;
    }

    private static Type ColumnType(IDataRecord reader, int index)
    {
        var type = reader.GetFieldType(index);
        return Nullable.GetUnderlyingType(type) ?? type;
    }

    internal static void ValidateColumnTypes(DataTableColumnTypes columnTypes)
    {
        if (columnTypes is not (DataTableColumnTypes.Text or DataTableColumnTypes.Schema))
            throw new ArgumentOutOfRangeException(nameof(columnTypes), columnTypes, null);
    }

    public static DataTable ToDataTable(CsvDataReader reader, DataTableColumnTypes columnTypes)
    {
        if (columnTypes == DataTableColumnTypes.Text)
            return ToDataTable(reader);
        ValidateColumnTypes(columnTypes);

        reader.AllowUndeclaredFields = true;
        var table = new DataTable();
        var hasRow = reader.Read();
        var fieldCount = hasRow ? reader.FieldCount : reader.Fields?.Length ?? 0;
        for (var index = 0; index < fieldCount; index++)
            table.Columns.Add(reader.GetName(index), reader.GetDataTableColumnType(index));

        if (hasRow)
            AddRows(table, reader, reader.HasRowNumber, useSchema: true);
        return table;
    }

    private static void AddRows(DataTable table, IDataReader reader, bool hasRowNumber, bool useSchema,
        bool validateLayout = false)
    {
        var fieldCount = table.Columns.Count;
        do
        {
            if (validateLayout && reader.FieldCount != fieldCount)
                throw new InvalidDataException("A DataTable requires the same column count throughout the input.");
            var row = table.NewRow();
            for (var index = 0; index < fieldCount; index++)
            {
                if (validateLayout && reader.GetName(index) != table.Columns[index].ColumnName)
                    throw new InvalidDataException($"A DataTable requires a stable name for column {index}.");
                var useValue = useSchema || (hasRowNumber && index == 0);
                if (validateLayout && useSchema && ColumnType(reader, index) != table.Columns[index].DataType)
                    throw new InvalidDataException($"A schema-typed DataTable requires a stable type for column {index}.");
                if (useValue)
                    row[index] = reader.IsDBNull(index) ? DBNull.Value : reader.GetValue(index) ?? DBNull.Value;
                else
                    row[index] = ReadText(reader, index) ?? (object)DBNull.Value;
            }

            table.Rows.Add(row);
        } while (reader.Read());
    }

    public static IEnumerable<IReadOnlyDictionary<string, object?>> ToDictionaries(IDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        while (reader.Read())
            yield return ReadDictionary(reader);
    }

    internal static IReadOnlyDictionary<string, object?> ReadDictionary(IDataRecord reader)
    {
        var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
        for (var index = 0; index < reader.FieldCount; index++)
        {
            var name = reader.GetName(index);
            if (!row.TryAdd(name, ReadValue(reader, index)))
                throw new InvalidDataException($"Duplicate field name '{name}' cannot be materialized as a dictionary.");
        }
        return row;
    }

    public static IEnumerable<object?[]> ToObjectArrays(IDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        while (reader.Read())
            yield return ReadObjectArray(reader);
    }

    internal static object?[] ReadObjectArray(IDataRecord reader)
    {
        var row = new object?[reader.FieldCount];
        for (var index = 0; index < row.Length; index++)
            row[index] = ReadValue(reader, index);
        return row;
    }

    private static object? ReadValue(IDataRecord reader, int index)
    {
        if (reader.IsDBNull(index))
            return null;
        var value = reader.GetValue(index);
        return value is DBNull ? null : value;
    }

    public static IEnumerable<string?[]> ToStringArrays(IDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        while (reader.Read())
            yield return ReadStringArray(reader);
    }

    internal static string?[] ReadStringArray(IDataRecord reader)
    {
        var values = new string?[reader.FieldCount];
        for (var index = 0; index < values.Length; index++)
            values[index] = ReadText(reader, index);
        return values;
    }

    private static string? ReadText(IDataRecord reader, int ordinal)
    {
        if (IsSourceNull(reader, ordinal))
            return null;
        if (reader is not DbDataReader || reader.GetFieldType(ordinal) == typeof(string))
            return reader.GetString(ordinal);

        return reader.GetValue(ordinal) switch
        {
            null or DBNull => null,
            byte[] bytes => Convert.ToBase64String(bytes),
            object value => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
    }

    private static bool IsSourceNull(IDataRecord reader, int ordinal)
        => reader is ISourceNullRecord source ? source.IsSourceNull(ordinal) : reader.IsDBNull(ordinal);
}
