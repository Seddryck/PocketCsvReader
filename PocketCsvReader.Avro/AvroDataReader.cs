using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Avro;

/// <summary>Reads typed rows from flat Avro columns, keeping at most one Arrow batch active.</summary>
public sealed class AvroDataReader : ArrowDataReader
{
    public AvroWriterSchema WriterSchema { get; }
    public bool UseClrLogicalTypes { get; }

    internal AvroDataReader(IArrowArrayStream stream, IReadOnlyList<string>? columns, bool useClrLogicalTypes = false)
        : base(stream, columns, field => useClrLogicalTypes
            ? LogicalFieldType(((AvroArrowStream)stream).WriterSchema, field) : FieldType(field))
    {
        WriterSchema = ((AvroArrowStream)stream).WriterSchema;
        UseClrLogicalTypes = useClrLogicalTypes;
    }

    internal static Type FieldType(Field field) => ArrowDataReader.ScalarFieldType(field);

    private static Type LogicalFieldType(AvroWriterSchema schema, Field field)
    {
        var logical = schema.Fields.FirstOrDefault(writer => writer.Name == field.Name);
        return logical?.LogicalType switch
        {
            "uuid" when logical.PhysicalType == "string" || logical.FixedSize == 16 => typeof(Guid),
            "timestamp-millis" or "timestamp-micros" or "local-timestamp-millis" or "local-timestamp-micros" => typeof(DateTime),
            "decimal" when logical.Precision is null or > 28 or < 1 || logical.Scale is < 0 or > 28 || logical.Scale > logical.Precision
                => throw new NotSupportedException($"Avro field '{field.Name}' has decimal precision or scale outside the supported CLR limits (precision 1–28, scale 0–precision)."),
            _ => FieldType(field),
        };
    }

    public override object GetValue(int ordinal)
    {
        if (!UseClrLogicalTypes || IsDBNull(ordinal))
            return base.GetValue(ordinal);
        var logical = WriterSchema.Fields.FirstOrDefault(field => field.Name == GetName(ordinal))?.LogicalType;
        if (logical is "timestamp-millis" or "timestamp-micros" or "local-timestamp-millis" or "local-timestamp-micros")
        {
            long raw = GetArray(ordinal) switch
            {
                TimestampArray timestamp => timestamp.GetValue(CurrentRow)!.Value,
                Int64Array integer => integer.GetValue(CurrentRow)!.Value,
                _ => throw new InvalidCastException(),
            };
            var kind = logical.StartsWith("local-", StringComparison.Ordinal) ? DateTimeKind.Unspecified : DateTimeKind.Utc;
            return DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks(checked(raw * (logical.EndsWith("millis", StringComparison.Ordinal) ? 10_000 : 10))), kind);
        }
        var value = base.GetValue(ordinal);
        return logical switch
        {
            "uuid" when value is string text => Guid.ParseExact(text, "D"),
            "uuid" when value is byte[] bytes => new Guid(bytes, bigEndian: true),
            "date" when value is DateTime date => DateTime.SpecifyKind(date, DateTimeKind.Unspecified),
            _ => value,
        };
    }

    public override string GetString(int ordinal)
        => UseClrLogicalTypes && GetFieldType(ordinal) == typeof(Guid) ? throw new InvalidCastException() : base.GetString(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
        => UseClrLogicalTypes && GetFieldType(ordinal) == typeof(Guid) ? throw new InvalidCastException() : base.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

    public override DateTime GetDateTime(int ordinal)
        => UseClrLogicalTypes ? (DateTime)GetValue(ordinal) : base.GetDateTime(ordinal);
}

