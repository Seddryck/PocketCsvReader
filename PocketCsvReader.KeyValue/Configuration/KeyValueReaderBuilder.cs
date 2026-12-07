using PocketCsvReader.Configuration;

namespace PocketCsvReader.KeyValue.Configuration;

public abstract class KeyValueReaderBuilder<TBuilder> : ReaderBuilder<TBuilder>
    where TBuilder : KeyValueReaderBuilder<TBuilder>
{
    private readonly KeyValueFormat _format;
    private ProjectedColumn[]? _projection;
    private bool _stableFieldLayout;
    private SchemaDescriptor? _inferredSchema;

    protected KeyValueReaderBuilder(KeyValueFormat format)
        : base(KeyValueProfile.DefaultParserOptimizations)
        => _format = format;

    /// <summary>Selects and names the output columns in configuration order.</summary>
    public TBuilder WithProjection(Func<ColumnProjectionBuilder, ColumnProjectionBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _projection = configure(new ColumnProjectionBuilder()).Build();
        return (TBuilder)this;
    }

    /// <summary>Reuses the first record's keys and order for subsequent records.</summary>
    /// <remarks>Field counts are checked. Renames and reordering with the same count may misassign values.</remarks>
    public TBuilder WithStableFieldLayout()
    {
        _stableFieldLayout = true;
        return (TBuilder)this;
    }

    protected sealed override ParserOptimizationOptions NormalizeParserOptimizations(ParserOptimizationOptions options)
        => options with { ReadAhead = false, RowCountAtStart = false };

    /// <summary>Projects the sampled keys in order. An explicit schema takes precedence over inferred types.</summary>
    public TBuilder WithInferredSchema(LabeledInferenceResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Columns.Count == 0) throw new ArgumentException("The sample contains no columns.", nameof(result));
        _inferredSchema = result.Schema;
        _projection = result.Columns.Select(column => new ProjectedColumn(column.Name, column.Name)).ToArray();
        _stableFieldLayout = false;
        return (TBuilder)this;
    }

    protected KeyValueReader BuildReader()
        => new(new KeyValueProfile(
            _format,
            BuildSchema() ?? _inferredSchema,
            BuildResource(),
            BuildParsers(),
            BuildParserOptimizations())
        {
            Projection = _projection,
            StableFieldLayout = _stableFieldLayout,
            Extractors = BuildExtractors(),
            Filters = BuildFilters(),
            Skip = Skip,
            Take = Take
        });
}
