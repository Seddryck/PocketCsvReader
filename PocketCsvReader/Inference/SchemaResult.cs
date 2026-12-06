using PocketCsvReader.Configuration;

namespace PocketCsvReader;

/// <summary>Describes the columns exposed by a reader in output order.</summary>
public interface ISchemaResult
{
    SchemaDescriptor Schema { get; }
    IReadOnlyList<ISchemaColumn> Columns { get; }
    IReadOnlyList<InferenceDiagnostic> Diagnostics { get; }
}

public interface ISchemaColumn
{
    string Name { get; }
    Type RuntimeType { get; }
    bool IsNullable { get; }
}

public sealed record SchemaColumn(string Name, Type RuntimeType, bool IsNullable) : ISchemaColumn;

/// <summary>Describes a tabular projection obtained from a declared schema or configured layout.</summary>
public sealed class SchemaResult : ISchemaResult
{
    public SchemaDescriptor Schema { get; }
    public IReadOnlyList<ISchemaColumn> Columns { get; }
    public IReadOnlyList<InferenceDiagnostic> Diagnostics { get; }

    internal SchemaResult(IEnumerable<FieldDescriptor> fields, IEnumerable<InferenceDiagnostic>? diagnostics = null,
        ComputedFieldDescriptor[]? computedFields = null)
    {
        Schema = new SchemaDescriptor.IndexedSchemaDescriptor { ComputedFields = computedFields ?? [] };
        var columns = new List<ISchemaColumn>();
        foreach (var field in fields)
        {
            Schema.Fields.Add(field);
            columns.Add(new SchemaColumn(field.Name!, field.RuntimeType, field.IsNullable));
        }
        foreach (var computed in Schema.ComputedFields)
            columns.Add(new SchemaColumn(computed.Field.Name!, computed.Field.RuntimeType, computed.Field.IsNullable));
        Columns = columns.AsReadOnly();
        Diagnostics = Array.AsReadOnly(diagnostics?.ToArray() ?? []);
    }

    internal static SchemaResult FromLayout(IEnumerable<string> names, SchemaDescriptor? schema, bool includeComputed = false)
        => new(names.Select((name, ordinal) =>
        {
            FieldDescriptor? field = null;
            if (schema?.IsMatchingByIndex == true && ordinal < schema.Fields.Length)
                field = schema.Fields[ordinal];
            else if (schema?.IsMatchingByName == true)
                schema.Fields.TryGetValue(name, out field);
            return field is null
                ? new FieldDescriptor(typeof(string), name, IsNullable: true)
                : field with { Name = name };
        }), computedFields: includeComputed ? schema?.ComputedFields : null);
}
