using PocketCsvReader.Configuration;

namespace PocketCsvReader.WebLogs.Configuration;

public sealed class CombinedLogReaderBuilder : ReaderBuilder<CombinedLogReaderBuilder>
{
    protected override ParserOptimizationOptions NormalizeParserOptimizations(ParserOptimizationOptions options)
        => options with { RowCountAtStart = false };

    public SourceBoundReaderBuilder<CombinedLogReader> From(ReaderSource source)
        => BindSource(Build, source);

    public CombinedLogReader Build()
        => new(new WebLogProfile(
            WebLogFormat.Combined,
            BuildSchema(),
            BuildResource(),
            BuildParsers(),
            BuildParserOptimizations()) { Extractors = BuildExtractors(), Filters = BuildFilters(), Skip = Skip, Take = Take });
}
