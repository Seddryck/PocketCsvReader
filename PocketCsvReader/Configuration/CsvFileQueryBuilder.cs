namespace PocketCsvReader.Configuration;

/// <summary>Configures partition discovery for an input path sequence.</summary>
public sealed class FilePartitionBuilder
{
    internal CsvReaderBuilder Reader { get; }
    private readonly IEnumerable<string> _paths;
    private readonly Func<string, Stream>? _open;

    internal FilePartitionBuilder(CsvReaderBuilder reader, IEnumerable<string> paths, Func<string, Stream>? open)
        => (Reader, _paths, _open) = (reader, paths, open);

    /// <summary>Configures a selector that is evaluated as paths are discovered.</summary>
    public CsvFileQueryBuilder<TPartition> FromPath<TPartition>(Func<string, TPartition> select)
    {
        ArgumentNullException.ThrowIfNull(select);
        return new(Reader, Discover());

        IEnumerable<PartitionedFile<TPartition>> Discover()
        {
            foreach (var path in _paths)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(path);
                yield return new PartitionedFile<TPartition>(
                    path, select(path), _open is null ? null : () => _open(path));
            }
        }
    }

    /// <summary>Extracts named string partitions from each complete filename.</summary>
    public CsvFileQueryBuilder<NamedPartitions> FromFileName(string pattern)
        => FromPath(new FileNamePartitionPattern(pattern).Extract);
}

/// <summary>Selects how a CSV path sequence supplies partition metadata.</summary>
public sealed class CsvFilePathBuilder
{
    private readonly FilePartitionBuilder _partitions;

    internal CsvFilePathBuilder(FilePartitionBuilder partitions) => _partitions = partitions;

    /// <summary>Appends an extraction stage to each selected file.</summary>
    public CsvFilePathBuilder WithExtractor(IExtractor extractor)
    {
        _partitions.Reader.WithExtractor(extractor);
        return this;
    }

    /// <summary>Decompresses each selected file before extraction.</summary>
    public CsvFilePathBuilder WithContainerCompression(string compression)
    {
        _partitions.Reader.WithContainerCompression(compression);
        return this;
    }

    /// <summary>Builds a query over the selected paths without a partition selector.</summary>
    public CsvFileQuery<bool> Build() => _partitions.FromPath(_ => true).Build();

    public CsvFileQueryBuilder<TPartition> WithPartitions<TPartition>(
        Func<FilePartitionBuilder, CsvFileQueryBuilder<TPartition>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return configure(_partitions) ?? throw new InvalidOperationException("Partition configuration returned null.");
    }
}

/// <summary>Builds a CSV query over files with partition metadata.</summary>
public sealed class CsvFileQueryBuilder<TPartition>
{
    private readonly CsvReaderBuilder _reader;
    private readonly Func<CsvProfile, CsvFileQuery<TPartition>> _build;

    internal CsvFileQueryBuilder(CsvReaderBuilder reader, IEnumerable<PartitionedFile<TPartition>> files)
        : this(reader, _ => files)
    {
    }

    internal CsvFileQueryBuilder(CsvReaderBuilder reader,
        Func<IReadOnlyList<PartitionCondition>, IEnumerable<PartitionedFile<TPartition>>> discover)
        => (_reader, _build) = (reader, profile => new(profile, discover));

    internal CsvFileQueryBuilder(CsvReaderBuilder reader, AsyncFileDiscovery<TPartition> discover)
        => (_reader, _build) = (reader, profile => new(profile, discover));

    /// <summary>Appends an extraction stage to each selected file.</summary>
    public CsvFileQueryBuilder<TPartition> WithExtractor(IExtractor extractor)
    {
        _reader.WithExtractor(extractor);
        return this;
    }

    /// <summary>Decompresses each selected file before extraction.</summary>
    public CsvFileQueryBuilder<TPartition> WithContainerCompression(string compression)
    {
        _reader.WithContainerCompression(compression);
        return this;
    }

    public CsvFileQuery<TPartition> Build() => _build(_reader.Build().Profile);
}
