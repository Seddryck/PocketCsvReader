using Apache.Arrow;
using BenchmarkDotNet.Attributes;
using PocketCsvReader.Arrow;
using PocketCsvReader.Configuration;
using PocketCsvReader.Parquet;

namespace PocketCsvReader.Benchmark.RealWorkloadWithCsv;

[MemoryDiagnoser]
public class ParquetArrowRealCsvBenchmark
{
    private const int BatchSize = 8192;
    private static readonly string[] ColumnNames =
        ["University", "FirstName", "LastName", "Quarter", "Score", "Credits", "RegistrationDate"];

    private readonly CsvReader _csvReader = new CsvReaderBuilder()
        .WithDialect(dialect => dialect.WithHeader())
        .WithSchema(schema => schema.Named()
            .WithField<string>(ColumnNames[0])
            .WithField<string>(ColumnNames[1])
            .WithField<string>(ColumnNames[2])
            .WithField<string>(ColumnNames[3])
            .WithField<decimal>(ColumnNames[4])
            .WithField<short>(ColumnNames[5])
            .WithField<DateOnly>(ColumnNames[6]))
        .Build();
    private readonly ParquetReader _parquetReader = new();
    private byte[] _csv = [];
    private byte[] _parquet = [];

    [GlobalSetup]
    public void Setup()
    {
        var fixture = new RealWorkloadWithCsvBenchmark { Scenario = RealWorkloadWithCsvBenchmark.CsvScenario.Utf8 };
        var records = fixture.GenerateRecords().ToArray();
        _csv = RealWorkloadWithCsvBenchmark.CreateCsv(records, isUtf16: false);
        _parquet = ParquetRealCsvBenchmark.CreateParquet(records);

        using (var stream = new MemoryStream(_csv, writable: false))
            Verify(_csvReader.ToArrowBatches(stream, BatchSize), records);
        using (var stream = new MemoryStream(_parquet, writable: false))
            Verify(_parquetReader.ToArrowBatches(stream, BatchSize), records);
    }

    [Benchmark(Baseline = true)]
    public int CsvUntunedToArrow()
    {
        using var stream = new MemoryStream(_csv, writable: false);
        return CountRows(_csvReader.ToArrowBatches(stream, BatchSize));
    }

    [Benchmark]
    public int ParquetSnappyToArrow()
    {
        using var stream = new MemoryStream(_parquet, writable: false);
        return CountRows(_parquetReader.ToArrowBatches(stream, BatchSize));
    }

    private static int CountRows(IEnumerable<RecordBatch> batches)
    {
        var rows = 0;
        foreach (var batch in batches)
        {
            using (batch)
                rows += batch.Length;
        }
        return rows;
    }

    private static void Verify(IEnumerable<RecordBatch> batches, RealWorkloadWithCsvBenchmark.Enrollment[] records)
    {
        var offset = 0;
        foreach (var batch in batches)
        {
            using (batch)
            {
                if (batch.Length != Math.Min(BatchSize, records.Length - offset) ||
                    !batch.Schema.FieldsList.Select(field => field.Name).SequenceEqual(ColumnNames))
                    throw new InvalidOperationException("Unexpected RealCsv Arrow batch shape.");

                var universities = (StringArray)batch.Column(0);
                var firstNames = (StringArray)batch.Column(1);
                var lastNames = (StringArray)batch.Column(2);
                var quarters = (StringArray)batch.Column(3);
                var scores = (Decimal128Array)batch.Column(4);
                var credits = (Int16Array)batch.Column(5);
                var dates = (Date32Array)batch.Column(6);
                for (var row = 0; row < batch.Length; row++)
                {
                    var record = records[offset++];
                    if (universities.GetString(row) != record.University || firstNames.GetString(row) != record.FirstName ||
                        lastNames.GetString(row) != record.LastName || quarters.GetString(row) != record.Quarter ||
                        scores.GetValue(row) != record.Score || credits.GetValue(row) != record.Credits ||
                        dates.GetDateOnly(row) != record.RegistrationDate)
                        throw new InvalidOperationException("An Arrow value differs from the RealCsv fixture.");
                }
            }
        }

        if (offset != records.Length)
            throw new InvalidOperationException("Unexpected RealCsv Arrow row count.");
    }
}
