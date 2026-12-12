using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using PocketCsvReader.Configuration;
using PocketCsvReader.Json.Configuration;

namespace PocketCsvReader.Ndjson.Configuration;
public class NdjsonReaderBuilder : ReaderBuilder<NdjsonReaderBuilder>
{
    private NdjsonDialectDescriptorBuilder? _dialectBuilder;
    private string[]? _projectedProperties;
    private bool _orderedProjection;
    private bool _allowMissingProjectedProperties;
    private string? _recordPath;
    private SchemaDescriptor? _inferredSchema;

    /// <summary>Selects the nodes exposed as rows using the supported JSONPath subset.</summary>
    public NdjsonReaderBuilder WithRecordPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        _recordPath = path;
        return this;
    }
    private bool _stableFieldLayout;

    public NdjsonReaderBuilder()
        : base(NdjsonProfile.DefaultParserOptimizations)
    { }

    public NdjsonReaderBuilder WithDialect(Func<NdjsonDialectDescriptorBuilder, NdjsonDialectDescriptorBuilder> func)
    {
        _dialectBuilder = func(_dialectBuilder ?? new NdjsonDialectDescriptorBuilder());
        return this;
    }
    public NdjsonReaderBuilder WithDialect(NdjsonDialectDescriptorBuilder dialectBuilder)
    {
        _dialectBuilder = dialectBuilder;
        return this;
    }

    /// <summary>
    /// Selects the JSON object properties exposed by each NDJSON record.
    /// Properties may occur in any order in the input and are exposed in projection order.
    /// </summary>
    public NdjsonReaderBuilder WithProjection(Func<JsonProjectionBuilder, JsonProjectionBuilder> configure)
        => ConfigureProjection(configure, ordered: false);

    /// <summary>
    /// Projects properties in the order in which they must occur in each NDJSON object.
    /// Non-projected properties may occur between projected properties.
    /// </summary>
    public NdjsonReaderBuilder WithOrderedProjection(Func<JsonProjectionBuilder, JsonProjectionBuilder> configure)
        => ConfigureProjection(configure, ordered: true);

    /// <summary>
    /// Trusts that every object has the same recursive JSON structure and property order.
    /// The first object establishes object property counts, array lengths, labels, and ordinals at every level.
    /// Later property names are validated as JSON syntax but are not decoded or compared; renames or reordering
    /// with the same count can therefore map values to the wrong ordinal. Structural drift is rejected.
    /// Scalar leaf types may still vary.
    /// </summary>
    public NdjsonReaderBuilder WithStableFieldLayout()
    {
        _stableFieldLayout = true;
        return this;
    }

    /// <inheritdoc cref="WithStableFieldLayout"/>
    [Obsolete("Use WithStableFieldLayout() instead.")]
    public NdjsonReaderBuilder WithStableObjectShape() => WithStableFieldLayout();

    private NdjsonReaderBuilder ConfigureProjection(
        Func<JsonProjectionBuilder, JsonProjectionBuilder> configure,
        bool ordered)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _projectedProperties = configure(new JsonProjectionBuilder()).Build();
        _orderedProjection = ordered;
        _allowMissingProjectedProperties = false;
        return this;
    }

    /// <summary>Projects the sampled columns in order. An explicit schema takes precedence over inferred types.</summary>
    public NdjsonReaderBuilder WithInferredSchema(LabeledInferenceResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Columns.Count == 0) throw new ArgumentException("The sample contains no columns.", nameof(result));
        _inferredSchema = result.Schema;
        _projectedProperties = result.Columns.Select(column => column.Name).ToArray();
        _orderedProjection = false;
        _allowMissingProjectedProperties = true;
        _stableFieldLayout = false;
        return this;
    }

    public SourceBoundReaderBuilder<NdjsonReader> From(ReaderSource source)
        => BindSource(Build, source);

    public NdjsonReader Build()
        => new(new NdjsonProfile(
            _dialectBuilder?.Build() ?? new NdjsonDialectDescriptor(LineTerminator: _inferredSchema is null ? "\r\n" : "\n"),
            BuildSchema() ?? _inferredSchema,
            BuildResource(),
            BuildParsers(),
            BuildParserOptimizations(),
            _projectedProperties,
            _orderedProjection,
            _stableFieldLayout,
            _recordPath)
        {
            Extractors = BuildExtractors(),
            Filters = BuildFilters(), Skip = Skip, Take = Take,
            AllowMissingProjectedProperties = _allowMissingProjectedProperties
        });
}
