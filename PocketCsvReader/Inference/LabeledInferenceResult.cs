using PocketCsvReader.Configuration;

namespace PocketCsvReader;

public sealed record LabeledInferenceOptions
{
    public int MaximumRecords { get; init; } = 1_000;

    /// <summary>Maximum bytes the parser may read while sampling, including read-ahead.</summary>
    /// <value>A positive byte limit, or null to limit sampling only by record count.</value>
    public long? MaximumBytes { get; init; }

    public bool RestoreStreamPosition { get; init; } = true;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRecords);
        if (MaximumBytes is long bytes) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes, nameof(MaximumBytes));
    }
}

public sealed record InferredColumn(
    string Name, Type RuntimeType, bool IsNullable,
    int ValueCount, int NullCount, int EmptyCount, int MissingCount) : ISchemaColumn;

public sealed record LabeledInferenceResult(
    SchemaDescriptor Schema, int SampledRecordCount,
    IReadOnlyList<InferredColumn> Columns, IReadOnlyList<InferenceDiagnostic> Diagnostics) : ISchemaResult
{
    IReadOnlyList<ISchemaColumn> ISchemaResult.Columns => Columns;
}
