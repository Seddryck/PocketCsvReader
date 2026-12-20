using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;
using System.Numerics;

namespace PocketCsvReader.Avro;

/// <summary>Reads typed rows from flat Avro columns, keeping at most one Arrow batch active.</summary>
public sealed class AvroDataReader : ArrowDataReader
{
    private readonly AvroWriterField?[]? _logicalFields;

    public AvroWriterSchema WriterSchema { get; }
    public bool UseClrLogicalTypes { get; }

    internal AvroDataReader(IArrowArrayStream stream, IReadOnlyList<string>? columns, bool useClrLogicalTypes = false)
        : base(stream, columns, field => useClrLogicalTypes
            ? LogicalFieldType(((IAvroSchemaStream)stream).WriterSchema, field) : FieldType(field))
    {
        WriterSchema = ((IAvroSchemaStream)stream).WriterSchema;
        UseClrLogicalTypes = useClrLogicalTypes;
        if (useClrLogicalTypes)
        {
            _logicalFields = Enumerable.Range(0, FieldCount).Select(ordinal =>
                WriterSchema.Fields.FirstOrDefault(field => field.Name == GetName(ordinal))).ToArray();
        }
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
        var field = _logicalFields?[ordinal];
        if (field is null)
            return base.GetValue(ordinal);
        var logical = field.LogicalType;
        if (logical is "timestamp-millis" or "timestamp-micros" or "local-timestamp-millis" or "local-timestamp-micros")
            return ReadTimestamp(ordinal, logical);
        if (logical == "decimal" && GetArray(ordinal) is Decimal128Array decimals)
            return ReadDecimal(field, decimals);

        return ConvertScalarValue(base.GetValue(ordinal), logical);
    }

    private static object ConvertScalarValue(object value, string? logical)
        => logical switch
        {
            "uuid" when value is string text => Guid.ParseExact(text, "D"),
            "uuid" when value is byte[] bytes => new Guid(bytes, bigEndian: true),
            "date" when value is DateTime date => DateTime.SpecifyKind(date, DateTimeKind.Unspecified),
            _ => value,
        };

    private DateTime ReadTimestamp(int ordinal, string logical)
    {
        long raw = GetArray(ordinal) switch
        {
            TimestampArray timestamp => timestamp.GetValue(CurrentRow) ?? throw new InvalidCastException(),
            Int64Array integer => integer.GetValue(CurrentRow) ?? throw new InvalidCastException(),
            _ => throw new InvalidCastException(),
        };
        var kind = logical.StartsWith("local-", StringComparison.Ordinal) ? DateTimeKind.Unspecified : DateTimeKind.Utc;
        long ticks = checked(raw * (logical.EndsWith("millis", StringComparison.Ordinal) ? 10_000 : 10));
        return DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks(ticks), kind);
    }

    private decimal ReadDecimal(AvroWriterField field, Decimal128Array decimals)
    {
        int precision = field.Precision ?? throw new InvalidDataException($"Avro field '{field.Name}' has no decimal precision.");
        var unscaled = new BigInteger(decimals.GetBytes(CurrentRow), isUnsigned: false, isBigEndian: false);
        if (BigInteger.Abs(unscaled) >= BigInteger.Pow(10, precision))
            throw new OverflowException($"Avro field '{field.Name}' exceeds its declared decimal precision.");
        var magnitude = BigInteger.Abs(unscaled);
        return new decimal(unchecked((int)(uint)(magnitude & uint.MaxValue)),
            unchecked((int)(uint)((magnitude >> 32) & uint.MaxValue)),
            unchecked((int)(uint)(magnitude >> 64)), unscaled.Sign < 0, (byte)(field.Scale ?? 0));
    }

    public override string GetString(int ordinal)
        => UseClrLogicalTypes && GetFieldType(ordinal) == typeof(Guid) ? throw new InvalidCastException() : base.GetString(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
        => UseClrLogicalTypes && GetFieldType(ordinal) == typeof(Guid) ? throw new InvalidCastException() : base.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

    public override decimal GetDecimal(int ordinal)
        => UseClrLogicalTypes ? (decimal)GetValue(ordinal) : base.GetDecimal(ordinal);

    public override DateTime GetDateTime(int ordinal)
        => UseClrLogicalTypes ? (DateTime)GetValue(ordinal) : base.GetDateTime(ordinal);
}
