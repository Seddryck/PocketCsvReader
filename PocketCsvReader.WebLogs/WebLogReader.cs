namespace PocketCsvReader.WebLogs;

public abstract class WebLogReader : FlatFileReader<WebLogProfile, WebLogDataReader>
{
    protected WebLogReader(WebLogProfile profile)
        : base(profile)
    { }

    protected override int StreamBufferSize => Profile.ParserOptimizations.BufferSize;

    internal override IEnumerable<string?>? SeekConfiguration => this is CommonLogReader or CombinedLogReader or W3cExtendedLogReader
        ? ["web-log", Profile.Format.ToString(), Profile.ParserOptimizations.HandleSpecialValues.ToString(),
            Profile.ParserOptimizations.UnescapeChars.ToString()]
        : null;

    internal override bool ReadsHeaderBeforeSeek => this is W3cExtendedLogReader;

    protected override WebLogDataReader CreateDataReader(Stream stream)
        => new(stream, Profile);

    protected override bool SupportsDecodedInput => true;

    protected override WebLogDataReader CreateDataReader(TextReader reader, bool leaveOpen)
        => new(reader, Profile, leaveOpen);

    public new IEnumerable<T> To<T>(string filename, Func<WebLogDataReader, T>? mapper = null)
        => mapper is null ? To<T>(OpenRead(filename)) : base.To(filename, mapper);

    public new IEnumerable<T> To<T>(Stream stream, Func<WebLogDataReader, T>? mapper = null)
        => mapper is null ? RowConstructor<T>.ReadRows(() => ToDataReader(stream)) : base.To(stream, mapper);

    public new IEnumerable<T> To<T>(ReaderSource source, Func<WebLogDataReader, T>? mapper = null)
        => MapSourceRows(source, mapper ?? RowConstructor<T>.CreateMapper<WebLogDataReader>());

    public new IEnumerable<T> To<T>(Func<WebLogDataReader, T>? mapper = null) => To(BoundSource, mapper);
}
