using Apache.Arrow;
using Apache.Arrow.Ipc;
using PocketCsvReader.Arrow;

namespace PocketCsvReader.Avro;

/// <summary>Reads typed rows from flat Avro columns, keeping at most one Arrow batch active.</summary>
public sealed class AvroDataReader : ArrowDataReader
{
    public AvroWriterSchema WriterSchema { get; }

    internal AvroDataReader(IArrowArrayStream stream, IReadOnlyList<string>? columns)
        : base(stream, columns, FieldType)
    {
        WriterSchema = ((AvroArrowStream)stream).WriterSchema;
    }

    internal static Type FieldType(Field field)
        => ArrowDataReader.ScalarFieldType(field);
}

