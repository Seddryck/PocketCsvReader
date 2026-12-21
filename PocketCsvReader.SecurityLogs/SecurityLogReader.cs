namespace PocketCsvReader.SecurityLogs;

public abstract class SecurityLogReader : FlatFileReader<SecurityLogProfile, SecurityLogDataReader>
{
    protected SecurityLogReader(SecurityLogProfile profile)
        : base(profile)
    { }

    protected override int StreamBufferSize => Profile.ParserOptimizations.BufferSize;

    internal override IEnumerable<string?>? SeekConfiguration => this is CefReader or LeefReader && Profile.Attributes is { } attributes
        ? ["security-log", Profile.Format.ToString(), Profile.ParserOptimizations.HandleSpecialValues.ToString(),
            Profile.ParserOptimizations.UnescapeChars.ToString(), .. attributes]
        : null;

    protected override SecurityLogDataReader CreateDataReader(Stream stream)
        => new(stream, Profile);

    protected override bool SupportsDecodedInput => true;

    protected override SecurityLogDataReader CreateDataReader(TextReader reader, bool leaveOpen)
        => new(reader, Profile, leaveOpen);

    public new IEnumerable<T> To<T>(string filename, Func<SecurityLogDataReader, T>? mapper = null)
        => mapper is null ? To<T>(OpenRead(filename)) : base.To(filename, mapper);

    public new IEnumerable<T> To<T>(Stream stream, Func<SecurityLogDataReader, T>? mapper = null)
        => mapper is null ? RowConstructor<T>.ReadRows(() => ToDataReader(stream)) : base.To(stream, mapper);

    public new IEnumerable<T> To<T>(ReaderSource source, Func<SecurityLogDataReader, T>? mapper = null)
        => MapSourceRows(source, mapper ?? RowConstructor<T>.CreateMapper<SecurityLogDataReader>());

    public new IEnumerable<T> To<T>(Func<SecurityLogDataReader, T>? mapper = null) => To(BoundSource, mapper);
}
