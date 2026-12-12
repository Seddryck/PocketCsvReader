using PocketCsvReader.FieldParsing;
using PocketCsvReader.KeyValue.Configuration;

namespace PocketCsvReader.KeyValue;

public sealed class KeyValueDataReader : LabeledDataReader<KeyValueProfile>
{
    public KeyValueDataReader(Stream stream, KeyValueProfile profile)
        : base(stream, profile, new StringMapper(profile.ParserOptimizations.PoolString))
    { }

    protected override bool HasStableLabelShape => Profile.StableFieldLayout || Profile.Projection is not null;

    protected override bool CacheInferredFieldParsers => Profile.StableFieldLayout;

    internal KeyValueDataReader(TextReader reader, KeyValueProfile profile, bool leaveOpen)
        : base(reader, profile, new StringMapper(profile.ParserOptimizations.PoolString), leaveOpen)
    { }

    protected override IRecordSource<KeyValueProfile> CreateTextRecordSource(TextReader reader, KeyValueProfile profile)
        => new KeyValueRecordSource(reader, profile);

    protected override IRecordSource<KeyValueProfile> CreateRecordSource(StreamReader reader, KeyValueProfile profile)
        => new KeyValueRecordSource(reader, profile);
}
