using PocketCsvReader.Configuration;

namespace PocketCsvReader.Media.Configuration;

/// <summary>Configures an explicit extraction pipeline and an ordered EXIF projection.</summary>
public sealed class ExifReaderBuilder
{
    private readonly List<IExtractor> _extractors = [];
    private readonly List<ExifColumn> _columns = [];
    private readonly HashSet<string> _columnNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Appends an extraction stage. The last stage must expose EXIF beginning at its TIFF header.</summary>
    public ExifReaderBuilder WithExtractor(IExtractor extractor)
    {
        ArgumentNullException.ThrowIfNull(extractor);
        _extractors.Add(extractor);
        return this;
    }

    /// <summary>Adds a typed column using a named or explicit EXIF tag.</summary>
    public ExifReaderBuilder WithTag<T>(ExifTag tag, string columnName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag.Directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tag.DirectoryOccurrence);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        if (!_columnNames.Add(columnName))
            throw new ArgumentException($"An EXIF column named '{columnName}' is already configured.", nameof(columnName));

        _columns.Add(new ExifColumn(tag, columnName, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T)));
        return this;
    }

    /// <summary>Adds a typed column by parser directory and numeric tag ID.</summary>
    /// <remarks>Directory occurrences are one-based among directories with the same name.</remarks>
    public ExifReaderBuilder WithTag<T>(string directory, int tagId, string columnName, int directoryOccurrence = 1)
        => WithTag<T>(new ExifTag(directory, tagId, directoryOccurrence), columnName);

    /// <summary>Creates a reader with an immutable snapshot of the configured stages and columns.</summary>
    public SourceBoundReaderBuilder<ExifReader> From(ReaderSource source)
        => new(Build, source);

    public ExifReader Build()
    {
        if (_extractors.Count == 0)
            throw new InvalidOperationException("Configure an EXIF payload extractor with WithExtractor before building the media reader.");
        return new ExifReader(_extractors.ToArray(), _columns.ToArray());
    }
}
