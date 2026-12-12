using PocketCsvReader.Configuration;

namespace PocketCsvReader.KeyValue.Configuration;

public sealed class LtsvReaderBuilder : KeyValueReaderBuilder<LtsvReaderBuilder>
{
    public LtsvReaderBuilder()
        : base(KeyValueFormat.Ltsv)
    { }

    public SourceBoundReaderBuilder<KeyValueReader> From(ReaderSource source)
        => BindSource(Build, source);

    public KeyValueReader Build() => BuildReader();
}
