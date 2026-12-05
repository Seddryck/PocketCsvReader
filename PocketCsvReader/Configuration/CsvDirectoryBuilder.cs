namespace PocketCsvReader.Configuration;

/// <summary>Selects how to discover named partitions beneath a root directory.</summary>
public sealed class CsvDirectoryBuilder
{
    private readonly Func<FileNamePartitionPattern?, string[]?, CsvFileQueryBuilder<NamedPartitions>> _configure;

    internal CsvDirectoryBuilder(CsvReaderBuilder reader, HivePartitionSource source, Func<string, Stream>? open)
        => _configure = (pattern, keys) => new(reader, conditions => source.Discover(conditions, pattern, open, keys));

    internal CsvDirectoryBuilder(CsvReaderBuilder reader, AsyncHivePartitionSource source)
        => _configure = (pattern, keys) => new(reader, new AsyncFileDiscovery<NamedPartitions>(
            conditions => source.Discover(conditions, pattern, keys), source.Open));

    public CsvFileQueryBuilder<NamedPartitions> WithPartitions(
        Func<CsvDirectoryBuilder, CsvFileQueryBuilder<NamedPartitions>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return configure(this) ?? throw new InvalidOperationException("Partition configuration returned null.");
    }

    /// <summary>Inherits named partitions from key=value directories below the root.</summary>
    public CsvFileQueryBuilder<NamedPartitions> HiveStyle()
        => _configure(null, null);

    /// <summary>Combines inherited directory partitions with additional captures from each filename.</summary>
    public CsvFileQueryBuilder<NamedPartitions> HiveStyle(string fileNamePattern)
        => _configure(new FileNamePartitionPattern(fileNamePattern), null);

    /// <summary>Maps directory names below the root to partition keys and selects files only at the specified depth.</summary>
    /// <param name="keys">Distinct, nonblank partition keys in order from the first directory below the root.</param>
    public CsvFileQueryBuilder<NamedPartitions> ByDirectoryLevel(params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Length == 0)
            throw new ArgumentException("At least one partition key is required.", nameof(keys));

        var distinctKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key) || !distinctKeys.Add(key))
                throw new ArgumentException("Partition keys must be distinct and nonblank.", nameof(keys));
        }

        return _configure(null, (string[])keys.Clone());
    }
}
