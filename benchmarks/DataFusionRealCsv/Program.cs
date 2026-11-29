using System.Diagnostics;
using System.Globalization;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Apache.DataFusion;
using PocketCsvReader.DataFusion;
using PocketCsvReader.Benchmark.RealWorkloadWithCsv;

const int Warmups = 12;
const int Rounds = 40;
const int PartitionCount = 5;
const int TargetShard = 2;
const string Quarter = "2025-Q2";
const string University = "Université libre de Bruxelles";
const int MinimumCredits = 30;
const string Sql = """
    SELECT COUNT(*) AS matches, SUM(credits) AS total_credits
    FROM enrollments
    WHERE shard = 'p2'
      AND quarter = '2025-Q2'
      AND university = 'Université libre de Bruxelles'
      AND credits >= 30
    """;

if (args.Length != 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var targetPartitions)
    || targetPartitions <= 0)
{
    Console.Error.WriteLine("Usage: DataFusionRealCsvBenchmark <samples.csv> <target-partitions>");
    return 2;
}

var resultPath = Path.GetFullPath(args[0]);
var data = Directory.CreateTempSubdirectory("realcsv-datafusion-");
try
{
    var fixture = new RealWorkloadWithCsvBenchmark { Scenario = RealWorkloadWithCsvBenchmark.CsvScenario.Utf8 };
    var records = fixture.GenerateRecords().ToArray();
    var raw = RealWorkloadWithCsvBenchmark.CreateCsv(records, isUtf16: false);
    var rows = Encoding.UTF8.GetString(raw).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    var header = rows[0].ToLowerInvariant();
    var candidates = records.Where((record, index) => index % PartitionCount == TargetShard
        && record.Quarter == Quarter && record.University == University).ToArray();
    var matchingRows = candidates.Where(record => record.Credits >= MinimumCredits).ToArray();
    var expected = (Matches: matchingRows.LongLength, Credits: matchingRows.Sum(record => (long)record.Credits));

    var flat = Path.Combine(data.FullName, "enrollments.csv");
    var hive = Path.Combine(data.FullName, "partitioned");
    using (var writer = new StreamWriter(flat) { NewLine = "\r\n" })
    {
        writer.WriteLine(header + ",shard");
        for (var row = 1; row < rows.Length; row++)
            writer.WriteLine($"{rows[row]},p{(row - 1) % PartitionCount}");
    }

    var hiveBytes = 0L;
    var selectedBytes = 0L;
    for (var shard = 0; shard < PartitionCount; shard++)
    {
        var directory = Directory.CreateDirectory(Path.Combine(hive, $"shard=p{shard}"));
        var filename = Path.Combine(directory.FullName, "enrollments.csv");
        using (var writer = new StreamWriter(filename) { NewLine = "\r\n" })
        {
            writer.WriteLine(header);
            for (var row = shard + 1; row < rows.Length; row += PartitionCount)
                writer.WriteLine(rows[row]);
        }

        var length = new FileInfo(filename).Length;
        hiveBytes += length;
        if (shard == TargetShard)
            selectedBytes = length;
    }

    CsvTableColumn[] csvColumns =
    [
        new("university", CsvTableColumnType.String), new("firstname", CsvTableColumnType.String),
        new("lastname", CsvTableColumnType.String), new("quarter", CsvTableColumnType.String),
        new("score", CsvTableColumnType.Decimal), new("credits", CsvTableColumnType.Int64),
        new("registrationdate", CsvTableColumnType.String),
    ];
    var basic = new CsvStreamingTableProvider(new CsvStreamingTableOptions
    {
        Columns = [.. csvColumns, new("shard", CsvTableColumnType.String)],
        Filenames = [flat],
    });
    var partitioned = new CsvStreamingTableProvider(new CsvStreamingTableOptions
    {
        Columns = csvColumns,
        HiveRoot = hive,
        PartitionColumns = ["shard"],
    });
    var indexed = new CsvStreamingTableProvider(new CsvStreamingTableOptions
    {
        Columns = csvColumns,
        HiveRoot = hive,
        PartitionColumns = ["shard"],
        BitmapIndexColumns = ["quarter", "university"],
    });
    var buildTimer = Stopwatch.StartNew();
    indexed.BuildIndexes();
    buildTimer.Stop();
    var sidecars = Directory.GetFiles(hive, "*.bitmap.idx", SearchOption.AllDirectories);
    if (sidecars.Length != PartitionCount)
        throw new InvalidOperationException($"Expected {PartitionCount} sidecars, found {sidecars.Length}.");
    Console.WriteLine($"Rows={records.Length}; shard rows={records.Length / PartitionCount}; equality candidates={candidates.Length}; result={expected}.");
    Console.WriteLine($"Bytes flat={new FileInfo(flat).Length}; all shards={hiveBytes}; selected={selectedBytes}; sidecars={sidecars.Sum(path => new FileInfo(path).Length)}; selected sidecar={new FileInfo(Path.Combine(hive, "shard=p2", "enrollments.csv.bitmap.idx")).Length}; index build ms={buildTimer.Elapsed.TotalMilliseconds:F2}.");

    var partitionOnlyRequest = new StreamingTableScanRequest([], [
        new("shard", StreamingTableFilterOperator.Equal, StreamingTableFilterValueKind.String, $"p{TargetShard}")
    ], null, false);
    using var native = CreateContext(targetPartitions);
    using var plain = CreateContext(targetPartitions);
    using var shardOnly = CreateContext(targetPartitions);
    using var rowFiltered = CreateContext(targetPartitions);
    using var bitmap = CreateContext(targetPartitions);

    using var schema = new MemoryStream();
    using (var writer = new ArrowStreamWriter(schema, basic.Schema, leaveOpen: true))
    {
        writer.WriteStart();
        writer.WriteEnd();
    }

    native.RegisterCsv("public", "enrollments", new Uri(flat).AbsoluteUri,
        new CsvReadOptions { HasHeader = true, SchemaIpc = schema.ToArray() });
    plain.RegisterStreamingTable("enrollments", new ResidualFilterProvider(basic, StreamingTableScanRequest.Empty));
    shardOnly.RegisterStreamingTable("enrollments", new ResidualFilterProvider(partitioned, partitionOnlyRequest));
    rowFiltered.RegisterStreamingTable("enrollments", partitioned);
    bitmap.RegisterStreamingTable("enrollments", indexed);
    (string Name, SessionContext Context)[] cases =
    [
        ("Native DataFusion CSV", native), ("PocketCsvReader basic", plain),
        ("Partition only", shardOnly), ("Partition + row filtering", rowFiltered),
        ("Partition + row filtering + bitmap", bitmap),
    ];

    foreach (var (_, context) in cases)
    {
        for (var warmup = 0; warmup < Warmups; warmup++)
            Verify(Execute(context));
    }

    using var measurements = new StreamWriter(resultPath);
    measurements.WriteLine("target_partitions,round,case,elapsed_ms");
    var samples = cases.Select(_ => new List<double>(Rounds)).ToArray();
    for (var round = 0; round < Rounds; round++)
    {
        var offset = round % cases.Length;
        var sweep = round / cases.Length;
        var direction = sweep % 2 == 0 ? 1 : -1;
        for (var ordinal = 0; ordinal < cases.Length; ordinal++)
        {
            var slot = (offset + (direction * ordinal) + cases.Length) % cases.Length;
            var (name, context) = cases[slot];
            var start = Stopwatch.GetTimestamp();
            var actual = Execute(context);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Verify(actual);
            samples[slot].Add(elapsed);
            measurements.WriteLine(FormattableString.Invariant($"{targetPartitions},{round + 1},{name},{elapsed:F6}"));
        }
    }

    for (var i = 0; i < cases.Length; i++)
    {
        samples[i].Sort();
        var durations = samples[i];
        var midpoint = Rounds / 2;
        var median = (durations[midpoint - 1] + durations[midpoint]) / 2;
        Console.WriteLine(FormattableString.Invariant(
            $"{cases[i].Name}: median {median:F3} ms, p10 {durations[(int)Math.Ceiling(0.1 * Rounds) - 1]:F3}, p90 {durations[(int)Math.Ceiling(0.9 * Rounds) - 1]:F3}"));
    }

    void Verify((long Matches, long Credits) actual)
    {
        if (actual != expected)
            throw new InvalidOperationException($"Expected {expected}, received {actual}.");
    }
}
finally
{
    foreach (var file in data.GetFiles("*", SearchOption.AllDirectories))
        file.Delete();
    foreach (var directory in data.GetDirectories("*", SearchOption.AllDirectories)
        .OrderByDescending(directory => directory.FullName.Length))
        directory.Delete();
    data.Delete();
}

return 0;

static SessionContext CreateContext(int targetPartitions) => SessionContext.CreateBuilder()
    .SetOption("datafusion.execution.target_partitions", targetPartitions.ToString(CultureInfo.InvariantCulture))
    .Build();

static (long Matches, long Credits) Execute(SessionContext context)
{
    using var result = context.Sql(Sql);
    using var stream = result.Collect();
    using var batch = stream.ReadNextRecordBatchAsync().GetAwaiter().GetResult();
    if (batch is null || batch.Length != 1)
        throw new InvalidOperationException("Expected one aggregate row.");

    return (((Int64Array)batch.Column(0)).GetValue(0)!.Value,
        ((Int64Array)batch.Column(1)).GetValue(0)!.Value);
}

sealed class ResidualFilterProvider(CsvStreamingTableProvider provider, StreamingTableScanRequest request) : StreamingTableProvider
{
    public override Schema Schema => provider.Schema;

    public override IArrowArrayStream Scan() => provider.Scan(request);
}
