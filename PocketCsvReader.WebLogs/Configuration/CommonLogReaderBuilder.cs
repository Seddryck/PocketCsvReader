using PocketCsvReader.Configuration;

namespace PocketCsvReader.WebLogs.Configuration;

public sealed class CommonLogReaderBuilder : ReaderBuilder<CommonLogReaderBuilder>
{
    protected override ParserOptimizationOptions NormalizeParserOptimizations(ParserOptimizationOptions options)
        => options with { RowCountAtStart = false };

    public SourceBoundReaderBuilder<CommonLogReader> From(ReaderSource source)
        => BindSource(Build, source);

    public CommonLogReader Build()
        => new(new WebLogProfile(
            WebLogFormat.Common,
            BuildSchema(),
            BuildResource(),
            BuildParsers(),
            BuildParserOptimizations()) { Extractors = BuildExtractors(), Filters = BuildFilters(), Skip = Skip, Take = Take });
}
