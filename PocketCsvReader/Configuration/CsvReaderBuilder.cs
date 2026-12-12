using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PocketCsvReader.Configuration;
public class CsvReaderBuilder : ReaderBuilder<CsvReaderBuilder>
{
    private DialectDescriptorBuilder _dialectBuilder = new();
    private RowNumberOptions? _rowNumber;
    private CsvColumnProjection? _projection;
    private int _batchParallelism = 1;
    private int _rowParallelism = 1;
    private bool _preserveBatchInputOrder = true;
    private bool _buildBatchesOnWorkers = true;

    /// <summary>Configures concurrent file reads for multi-input CSV readers.</summary>
    /// <param name="maxDegreeOfParallelism">Maximum active input readers. One uses sequential reading.</param>
    /// <param name="preserveInputOrder">Whether to deliver each input in its original order.</param>
    public CsvReaderBuilder WithBatchParallelism(int maxDegreeOfParallelism, bool preserveInputOrder = true)
        => WithParallelFiles(maxDegreeOfParallelism, preserveInputOrder);

    /// <summary>Reads multiple CSV inputs concurrently.</summary>
    /// <param name="maxDegreeOfParallelism">Maximum active input readers. One uses sequential reading.</param>
    /// <param name="preserveInputOrder">Whether to deliver each input in its original order.</param>
    public CsvReaderBuilder WithParallelFiles(int maxDegreeOfParallelism, bool preserveInputOrder = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, 1);
        _batchParallelism = maxDegreeOfParallelism;
        _preserveBatchInputOrder = preserveInputOrder;
        return this;
    }

    /// <summary>Builds Arrow batches on the consumer for this reader.</summary>
    /// <remarks>This opt-out takes precedence over Arrow conversion options. CSV file parallelism still applies.</remarks>
    public CsvReaderBuilder WithoutBuildBatchesOnWorkers()
    {
        _buildBatchesOnWorkers = false;
        return this;
    }

    /// <summary>Maps rows from one CSV input concurrently and emits the results in source order.</summary>
    /// <param name="maxDegreeOfParallelism">Maximum active mapping workers. One uses sequential mapping.</param>
    /// <remarks>Applies to MapRows, MapRowsAsync, To, and ToAsync. Mappers and any parsers they invoke must be thread-safe.</remarks>
    public CsvReaderBuilder WithParallelRowProcessing(int maxDegreeOfParallelism)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, 1);
        _rowParallelism = maxDegreeOfParallelism;
        return this;
    }

    /// <summary>Selects source columns by exact header name in the requested output order.</summary>
    public CsvReaderBuilder WithProjection(params string[] columns)
    {
        _projection = new CsvColumnProjection(columns);
        return this;
    }

    /// <summary>Selects source columns by zero-based ordinal in the requested output order.</summary>
    public CsvReaderBuilder WithProjection(params int[] ordinals)
    {
        _projection = new CsvColumnProjection(ordinals);
        return this;
    }
    private ICsvDirectoryResolver? _directoryResolver;

    /// <summary>Selects paths whose partition metadata will be configured with WithPartitions.</summary>
    public CsvFilePathBuilder FromFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new(new(this, paths, null));
    }

    /// <summary>Selects paths and a deferred stream opener for those paths.</summary>
    public CsvFilePathBuilder FromFiles(IEnumerable<string> paths, Func<string, Stream> open)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(open);
        return new(new(this, paths, open));
    }

    /// <summary>Selects files with existing partition metadata.</summary>
    public CsvFileQueryBuilder<TPartition> FromFiles<TPartition>(IEnumerable<PartitionedFile<TPartition>> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return new(this, files);
    }

    /// <summary>Prepends a generated integer column, numbered from one across the returned records.</summary>
    public CsvReaderBuilder WithRowNumber(string columnName = "rowNumber")
    {
        var options = new RowNumberOptions(columnName);
        options.Validate();
        _rowNumber = options;
        return this;
    }

    /// <summary>Disables the generated row-number column.</summary>
    public CsvReaderBuilder WithoutRowNumber()
    {
        _rowNumber = null;
        return this;
    }
    private StreamInitializationOptions _streamInitialization = StreamInitializationOptions.Default;

    public CsvReaderBuilder WithStreamInitialization(StreamInitializationOptions options)
    {
        _streamInitialization = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }
    private DialectDescriptor? _dialect;

    public CsvReaderBuilder WithDialect(Func<DialectDescriptorBuilder, DialectDescriptorBuilder> func)
    {
        _dialect = null;
        _dialectBuilder = func(_dialectBuilder);
        return this;
    }
    public CsvReaderBuilder WithDialect(DialectDescriptorBuilder dialectBuilder)
    {
        _dialect = null;
        _dialectBuilder = dialectBuilder;
        return this;
    }

    public CsvReaderBuilder WithDialect(DialectDescriptor dialect)
    {
        _dialect = dialect ?? throw new ArgumentNullException(nameof(dialect));
        return this;
    }

    /// <summary>Configures how this builder resolves directory URIs.</summary>
    public CsvReaderBuilder WithDirectoryResolver(ICsvDirectoryResolver resolver)
    {
        _directoryResolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        return this;
    }

    /// <summary>Selects files matching a filename glob beneath a root directory.</summary>
    public CsvDirectoryBuilder FromDirectory(string root, string searchPattern)
        => CreateDirectoryBuilder(root, searchPattern, null);

    /// <summary>Selects files matching a filename glob beneath an absolute directory URI.</summary>
    public CsvDirectoryBuilder FromDirectory(Uri root, string searchPattern)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!root.IsAbsoluteUri)
            throw new ArgumentException("An absolute directory URI is required.", nameof(root));
        HivePartitionSource.ValidateSearchPattern(searchPattern);

        var resolver = _directoryResolver
            ?? throw new InvalidOperationException("Configure a directory URI resolver with WithDirectoryResolver first.");
        return resolver.Resolve(this, root, searchPattern);
    }

    /// <summary>Selects files beneath a root directory and supplies a deferred opener for accepted paths.</summary>
    public CsvDirectoryBuilder FromDirectory(string root, string searchPattern, Func<string, Stream> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return CreateDirectoryBuilder(root, searchPattern, open);
    }

    private CsvDirectoryBuilder CreateDirectoryBuilder(string root, string searchPattern, Func<string, Stream>? open)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        HivePartitionSource.ValidateSearchPattern(searchPattern);
        return new(this, new HivePartitionSource(Path.GetFullPath(root), searchPattern), open);
    }

    public SourceBoundReaderBuilder<CsvReader> From(ReaderSource source)
        => BindSource(Build, source);

    public CsvReader Build()
    {
        var dialect = _dialect ?? _dialectBuilder.Build();
        if (!dialect.Header && _projection?.UsesNames == true)
            throw new InvalidOperationException("Name-based CSV projection requires a header. Use source ordinals for a headerless input.");

        var profile = new CsvProfile(
            dialect,
            BuildSchema(),
            BuildResource(),
            BuildParsers())
        {
            ParserOptimizations = BuildParserOptimizations(),
            StreamInitialization = _streamInitialization,
            Extractors = BuildExtractors(),
            Filters = BuildFilters(),
            Skip = Skip,
            Take = Take,
            Projection = _projection,
            RowNumber = _rowNumber,
            BatchParallelism = _batchParallelism,
            BuildBatchesOnWorkers = _buildBatchesOnWorkers,
            RowParallelism = _rowParallelism,
            PreserveBatchInputOrder = _preserveBatchInputOrder
        };
        return new CsvReader(profile);
    }
}
