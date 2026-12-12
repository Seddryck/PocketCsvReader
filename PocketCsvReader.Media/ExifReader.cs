using System.Data.Common;
using MetadataExtractor.Formats.Tiff;
using MetadataDirectory = MetadataExtractor.Directory;

namespace PocketCsvReader.Media;

/// <summary>Creates forward-only readers over images whose extractors expose TIFF-framed EXIF.</summary>
public sealed class ExifReader : ReaderWithSource, IRowReader
{
    private readonly IExtractor[] _extractors;
    private readonly ExifColumn[] _columns;
    private readonly Dictionary<string, int> _ordinals;

    internal ExifReader(IExtractor[] extractors, ExifColumn[] columns)
    {
        _extractors = extractors;
        _columns = columns;
        _ordinals = new Dictionary<string, int>(columns.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columns.Length; i++)
            _ordinals.Add(columns[i].Name, i);
    }

    /// <summary>Opens each path on demand as the reader advances.</summary>
    [Obsolete(LegacyReaderOverloads.Files)]
    public IAsyncDataReader ToDataReader(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return ToDataReader(paths.Select<string, Func<Stream>>(path => () => File.OpenRead(path)));
    }

    /// <summary>Invokes each stream factory on demand and owns the returned stream.</summary>
    /// <remarks>Consume the current record before advancing. Each image stream closes before its row is returned.</remarks>
    [Obsolete(LegacyReaderOverloads.Factories)]
    public IAsyncDataReader ToDataReader(IEnumerable<Func<Stream>> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return new ExifDataReader(sources, _extractors, _columns, _ordinals);
    }

    /// <summary>Exposes EXIF rows from paths through the standard database reader API.</summary>
    [Obsolete(LegacyReaderOverloads.Files)]
    public DbDataReader ToDbDataReader(IEnumerable<string> paths) => new DbDataReaderAdapter(ToDataReader(paths));

    /// <summary>Exposes EXIF rows from lazy stream factories, including <see cref="From.Glob"/>.</summary>
    [Obsolete(LegacyReaderOverloads.Factories)]
    public DbDataReader ToDbDataReader(IEnumerable<Func<Stream>> sources) => new DbDataReaderAdapter(ToDataReader(sources));

    public IAsyncDataReader ToDataReader(ReaderSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate(nameof(ExifReader), allowsText: false, useAsync: true);
        return new ExifDataReader(null, _extractors, _columns, _ordinals, source);
    }

    public IAsyncDataReader ToDataReader() => ToDataReader(BoundSource);

    public DbDataReader ToDbDataReader(ReaderSource source) => new DbDataReaderAdapter(ToDataReader(source));

    public DbDataReader ToDbDataReader() => ToDbDataReader(BoundSource);

    public IReadOnlyList<ExifTagInfo> ReadTags(ReaderSource source)
        => ReaderSourceOperations.Open(source, nameof(ExifReader), stream =>
        {
            using (stream)
                return ReadTags(stream);
        });

    public IReadOnlyList<ExifTagInfo> ReadTags() => ReadTags(BoundSource);

    /// <summary>Lists the directory identifiers and numeric tag IDs exposed for one image.</summary>
    /// <remarks>Uses the configured extractors and leaves the caller's source open.</remarks>
    public IReadOnlyList<ExifTagInfo> ReadTags(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var directories = ReadDirectories(source, _extractors);
        var tags = new List<ExifTagInfo>();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            int occurrence = occurrences.GetValueOrDefault(directory.Name) + 1;
            occurrences[directory.Name] = occurrence;
            foreach (var tag in directory.Tags)
                tags.Add(new ExifTagInfo(new ExifTag(directory.Name, tag.Type, occurrence), tag.Name));
        }
        return tags;
    }

    internal static IReadOnlyList<MetadataDirectory> ReadDirectories(Stream source, ReadOnlySpan<IExtractor> stages)
    {
        if (stages.IsEmpty)
            return TiffMetadataReader.ReadMetadata(source);

        var payload = stages[0].Extract(source);
        if (payload is null || ReferenceEquals(payload, source))
            throw new InvalidDataException("An EXIF extractor must return a distinct payload stream.");

        using (payload)
        {
            if (!payload.CanRead)
                throw new InvalidDataException("The extracted EXIF payload is not readable.");
            return ReadDirectories(payload, stages[1..]);
        }
    }
}
