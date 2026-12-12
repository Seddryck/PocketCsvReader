using PocketCsvReader.Configuration;

namespace PocketCsvReader.KeyValue.Configuration;

public sealed class LogfmtReaderBuilder : KeyValueReaderBuilder<LogfmtReaderBuilder>
{
    public LogfmtReaderBuilder()
        : base(KeyValueFormat.Logfmt)
    { }

    public SourceBoundReaderBuilder<KeyValueReader> From(ReaderSource source)
        => BindSource(Build, source);

    public KeyValueReader Build() => BuildReader();
}
