using PocketCsvReader;

namespace PocketCsvReader.FixedWidth;

public sealed class FixedWidthReader : FlatFileReader<FixedWidthProfile, FixedWidthDataReader>
{
    public FixedWidthReader(FixedWidthProfile profile)
        : base(profile)
    { }

    protected override int StreamBufferSize => Profile.ParserOptimizations.BufferSize;

    internal override IEnumerable<string?> SeekConfiguration =>
        ["fixed-width", Profile.Descriptor.LineTerminator, Profile.Descriptor.AllowTrailingCharacters.ToString(),
            Profile.ParserOptimizations.HandleSpecialValues.ToString(),
            .. Profile.Descriptor.Fields.SelectMany(field => new[] { field.Name,
                field.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
                field.Width.ToString(System.Globalization.CultureInfo.InvariantCulture),
                field.Padding.ToString(), field.PaddingChar.ToString() }),
            .. (Profile.Descriptor.Header ? new[] { "header" } : [])
        ];

    internal override bool ReadsHeaderBeforeSeek => Profile.Descriptor.Header;

    protected override FixedWidthDataReader CreateDataReader(Stream stream)
        => new(stream, Profile);

    protected override bool SupportsDecodedInput => true;

    protected override FixedWidthDataReader CreateDataReader(TextReader reader, bool leaveOpen)
        => new(reader, Profile, leaveOpen);

    /// <summary>Describes the configured columns without opening an input file.</summary>
    public SchemaResult ReadSchema()
        => SchemaResult.FromLayout(Profile.Descriptor.Fields.Select(field => field.Name), Profile.Schema, includeComputed: true);

    public new IEnumerable<T> To<T>(string filename, Func<FixedWidthDataReader, T>? mapper = null)
        => mapper is null ? To<T>(OpenRead(filename)) : base.To(filename, mapper);

    public new IEnumerable<T> To<T>(Stream stream, Func<FixedWidthDataReader, T>? mapper = null)
        => mapper is null
            ? RowConstructor<T>.ReadRows(() => ToDataReader(stream), resolveBeforeReading: true)
            : base.To(stream, mapper);

    public new IEnumerable<T> To<T>(ReaderSource source, Func<FixedWidthDataReader, T>? mapper = null)
        => MapSourceRows(source, mapper ?? RowConstructor<T>.CreateMapper<FixedWidthDataReader>());

    public new IEnumerable<T> To<T>(Func<FixedWidthDataReader, T>? mapper = null) => To(BoundSource, mapper);
}
