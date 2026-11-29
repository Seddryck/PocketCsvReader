using System.Data;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Engines;
using ParquetSharp;
using PocketCsvReader.Parquet;

namespace PocketCsvReader.Benchmark.RealWorkloadWithCsv;

[MemoryDiagnoser]
public class ParquetRealCsvBenchmark
{
    private readonly Consumer _consumer = new();
    private readonly CsvReader _csvReader = new(new CsvProfile(new(Header: true)));
    private readonly ParquetReader _parquetReader = new();
    private byte[] _csv = [];
    private byte[] _parquet = [];

    [GlobalSetup]
    public void Setup()
    {
        var fixture = new RealWorkloadWithCsvBenchmark { Scenario = RealWorkloadWithCsvBenchmark.CsvScenario.Utf8 };
        var records = fixture.GenerateRecords().ToArray();
        _csv = RealWorkloadWithCsvBenchmark.CreateCsv(records, isUtf16: false);
        _parquet = CreateParquet(records);

        using (var csv = OpenCsv())
            Verify(csv, records, () => csv.GetDate(6));
        using (var parquet = OpenParquet())
            Verify(parquet, records, () => DateOnly.FromDateTime(parquet.GetFieldValue<Date>(6).DateTime));

        Console.WriteLine($"RealCsv fixture: {records.Length:N0} rows; CSV {_csv.Length:N0} bytes; Parquet {_parquet.Length:N0} bytes.");
    }

    [Benchmark(Baseline = true)]
    public void CsvUntuned()
    {
        using var reader = OpenCsv();
        while (reader.Read())
            Consume(reader, reader.GetDate(6));
    }

    [Benchmark]
    public void ParquetSnappy()
    {
        using var reader = OpenParquet();
        while (reader.Read())
            Consume(reader, DateOnly.FromDateTime(reader.GetFieldValue<Date>(6).DateTime));
    }

    internal static byte[] CreateParquet(RealWorkloadWithCsvBenchmark.Enrollment[] records)
    {
        using var stream = new MemoryStream();
        using var scoreType = LogicalType.Decimal(3, 1);
        Column[] columns =
        [
            new Column<string>("University"),
            new Column<string>("FirstName"),
            new Column<string>("LastName"),
            new Column<string>("Quarter"),
            new Column<decimal>("Score", scoreType),
            new Column<short>("Credits"),
            new Column<Date>("RegistrationDate"),
        ];

        using var writer = new ParquetFileWriter(stream, columns, compression: ParquetSharp.Compression.Snappy, leaveOpen: true);
        using (var group = writer.AppendRowGroup())
        {
            WriteColumn(group, records, record => record.University);
            WriteColumn(group, records, record => record.FirstName);
            WriteColumn(group, records, record => record.LastName);
            WriteColumn(group, records, record => record.Quarter);
            WriteColumn(group, records, record => record.Score);
            WriteColumn(group, records, record => record.Credits);
            WriteColumn(group, records, record => new Date(record.RegistrationDate.ToDateTime(TimeOnly.MinValue)));
        }

        writer.Close();
        return stream.ToArray();
    }

    private static void WriteColumn<T>(RowGroupWriter group, RealWorkloadWithCsvBenchmark.Enrollment[] records,
        Func<RealWorkloadWithCsvBenchmark.Enrollment, T> select)
    {
        using var column = group.NextColumn().LogicalWriter<T>();
        column.WriteBatch(Array.ConvertAll(records, record => select(record)));
    }

    private static void Verify(IDataReader reader, RealWorkloadWithCsvBenchmark.Enrollment[] records, Func<DateOnly> readDate)
    {
        foreach (var record in records)
        {
            if (!reader.Read() || reader.GetString(0) != record.University || reader.GetString(1) != record.FirstName ||
                reader.GetString(2) != record.LastName || reader.GetString(3) != record.Quarter ||
                reader.GetDecimal(4) != record.Score || reader.GetInt16(5) != record.Credits ||
                readDate() != record.RegistrationDate)
                throw new InvalidOperationException("The reader returned values that differ from the RealCsv fixture.");
        }

        if (reader.Read())
            throw new InvalidOperationException("The reader returned more rows than the RealCsv fixture.");
    }

    private CsvDataReader OpenCsv() => _csvReader.ToDataReader(new MemoryStream(_csv, writable: false));

    private ParquetDataReader OpenParquet() => _parquetReader.ToDataReader(new MemoryStream(_parquet, writable: false));

    private void Consume(IDataRecord reader, DateOnly date)
    {
        _consumer.Consume(reader.GetString(0));
        _consumer.Consume(reader.GetString(1));
        _consumer.Consume(reader.GetString(2));
        _consumer.Consume(reader.GetString(3));
        _consumer.Consume(reader.GetDecimal(4));
        _consumer.Consume(reader.GetInt16(5));
        _consumer.Consume(date.DayNumber);
    }
}
