using System.Text;
using System.Text.Json;

namespace PocketCsvReader.Avro;

/// <summary>The original Avro object container header, before Arrow conversion.</summary>
public sealed class AvroWriterSchema
{
    public JsonElement Root { get; }
    public string Codec { get; }
    public IReadOnlyList<AvroWriterField> Fields { get; }

    internal AvroWriterSchema(JsonElement root, string codec)
    {
        Root = root;
        Codec = codec;
        Fields = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("fields", out var fields)
            ? Array.AsReadOnly(fields.EnumerateArray().Select(field => new AvroWriterField(
                field.GetProperty("name").GetString() ?? throw new InvalidDataException("Missing Avro field name."), field.GetProperty("type"))).ToArray())
            : Array.Empty<AvroWriterField>();
    }

    /// <summary>Reports shapes that cannot be represented as scalar columns.</summary>
    public IEnumerable<string> ScalarDiagnostics()
    {
        if (AvroWriterField.PhysicalTypeOf(Root) != "record")
            yield return "The Avro root must be a record for scalar reading.";
        foreach (var field in Fields)
        {
            if (field.NonNullBranches.Count != 1 && field.PhysicalType != "null")
                yield return $"Avro field '{field.Name}' has an incompatible scalar union.";
            else if (field.PhysicalType is "record" or "array" or "map" or "union")
                yield return $"Avro field '{field.Name}' has unsupported scalar type '{field.PhysicalType}'.";
        }
    }

    public void ValidateScalarSchema()
    {
        var diagnostics = ScalarDiagnostics().ToArray();
        if (diagnostics.Length != 0)
            throw new NotSupportedException(string.Join(" ", diagnostics));
    }

    internal static AvroWriterSchema ReadHeader(Stream header)
    {
        header.Position = 4; // The native decoder has already verified the magic bytes.
        byte[]? schema = null;
        string codec = "null";
        long count;
        while ((count = ReadLong(header)) != 0)
        {
            if (count < 0)
            {
                count = checked(-count);
                _ = ReadLong(header);
            }
            for (long i = 0; i < count; i++)
            {
                string key = Encoding.UTF8.GetString(ReadBytes(header));
                byte[] value = ReadBytes(header);
                if (key == "avro.schema") schema = value;
                else if (key == "avro.codec") codec = Encoding.UTF8.GetString(value);
            }
        }
        using var document = JsonDocument.Parse(schema ?? throw new InvalidDataException("Missing Avro writer schema."));
        return new(document.RootElement.Clone(), codec);
    }

    private static byte[] ReadBytes(Stream input)
    {
        int length = checked((int)ReadLong(input));
        if (length < 0 || length > input.Length - input.Position)
            throw new InvalidDataException("Invalid Avro header metadata length.");
        var result = new byte[length];
        input.ReadExactly(result);
        return result;
    }

    private static long ReadLong(Stream input)
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            int next = input.ReadByte();
            if (next < 0) throw new EndOfStreamException();
            value |= (ulong)(next & 127) << shift;
            if (next < 128) return (long)(value >> 1) ^ -(long)(value & 1);
        }
        throw new InvalidDataException("Invalid Avro header integer.");
    }
}

/// <summary>Original field schema, including any logical annotation and union branches.</summary>
public sealed class AvroWriterField
{
    public string Name { get; }
    public JsonElement Schema { get; }
    public IReadOnlyList<JsonElement> Branches { get; }
    internal IReadOnlyList<JsonElement> NonNullBranches { get; }
    public bool IsNullable => Branches.Any(branch => PhysicalTypeOf(branch) == "null");
    public JsonElement ScalarSchema => NonNullBranches.Count == 1 ? NonNullBranches[0] : Schema;
    public string PhysicalType => PhysicalTypeOf(ScalarSchema);
    public string? LogicalType => Property("logicalType")?.GetString();
    public int? FixedSize => Property("size")?.GetInt32();
    public int? Precision => Property("precision")?.GetInt32();
    public int? Scale => Property("scale")?.GetInt32();

    internal AvroWriterField(string name, JsonElement schema)
    {
        Name = name;
        Schema = schema;
        Branches = Array.AsReadOnly(schema.ValueKind == JsonValueKind.Array ? schema.EnumerateArray().ToArray() : new[] { schema });
        NonNullBranches = Array.AsReadOnly(Branches.Where(branch => PhysicalTypeOf(branch) != "null").ToArray());
    }

    private JsonElement? Property(string name)
        => ScalarSchema.ValueKind == JsonValueKind.Object && ScalarSchema.TryGetProperty(name, out var value) ? value : null;

    internal static string PhysicalTypeOf(JsonElement schema) => schema.ValueKind switch
    {
        JsonValueKind.String => schema.GetString() ?? throw new InvalidDataException("Missing Avro physical type."),
        JsonValueKind.Object => PhysicalTypeOf(schema.GetProperty("type")),
        _ => "union",
    };
}
