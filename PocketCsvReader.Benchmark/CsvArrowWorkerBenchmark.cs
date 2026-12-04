using System.Diagnostics;
using Apache.Arrow;
using PocketCsvReader.Arrow;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Benchmark;

internal static class CsvArrowWorkerBenchmark
{
    private const int BatchSize = 1_024;
    private const int Trials = 5;

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("pocketcsv-arrow-workers-");
        try
        {
            Console.WriteLine("layout,columns,workers,ordered,conversion,rows_per_second,first_batch_ms,managed_bytes");
            await RunLayout("balanced", directory.FullName, [16_384, 16_384, 16_384, 16_384]);
            await RunLayout("uneven", directory.FullName, [40_003, 5_011, 19_997, 525]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task RunLayout(string layout, string directory, int[] sizes)
    {
        var files = WriteInputs(directory, sizes);
        var scenarios = from columns in new[] { 2, 4 }
                        from workers in new[] { 2, 4 }
                        from ordered in new[] { true, false }
                        select (columns, workers, ordered);
        foreach (var (columns, workers, ordered) in scenarios)
        {
            string[] projection = columns == 2 ? ["Id", "Name"] : ["Id", "Name", "Metric", "Category"];
            var reader = new CsvReaderBuilder()
                .WithDialect(dialect => dialect.WithHeader().WithLineTerminator("\n"))
                .WithStreamInitialization(StreamInitializationOptions.Utf8)
                .WithSchema(schema => schema.Named().WithField<int>("Id").WithField<string>("Name")
                    .WithField<int>("Metric").WithField<string>("Category"))
                .WithProjection(projection)
                .WithPositionTracking()
                .WithBatchParallelism(workers, ordered)
                .Build();

            var consumerOptions = new ArrowOptions { BatchSize = BatchSize, BuildBatchesOnWorkers = false };
            var workerOptions = new ArrowOptions { BatchSize = BatchSize };
            var expected = new CsvRowSource?[sizes.Sum()];
            var actual = new CsvRowSource?[expected.Length];
            await Validate(reader.ToArrowBatchesAsync(files, consumerOptions), files, sizes, projection, ordered, expected);
            await Validate(reader.ToArrowBatchesAsync(files, workerOptions), files, sizes, projection, ordered, actual);
            if (!expected.SequenceEqual(actual))
                throw new InvalidDataException("Worker and consumer source positions differ.");

            // Validation warms both paths. Alternate the order within each measured pair.
            var consumer = new List<Sample>();
            var worker = new List<Sample>();
            for (int trial = 0; trial < Trials; trial++)
            {
                bool workerFirst = trial % 2 != 0;
                foreach (bool buildOnWorkers in new[] { workerFirst, !workerFirst })
                {
                    var options = buildOnWorkers ? workerOptions : consumerOptions;
                    var samples = buildOnWorkers ? worker : consumer;
                    samples.Add(await Measure(reader.ToArrowBatchesAsync(files, options), expected.Length));
                }
            }

            Report("consumer", consumer);
            Report("worker", worker);

            void Report(string conversion, List<Sample> samples)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"{layout},{columns},{workers},{ordered},{conversion},{Median(samples.Select(s => s.RowsPerSecond)):F0},{Median(samples.Select(s => s.FirstBatchMs)):F3},{Median(samples.Select(s => (double)s.ManagedBytes)):F0}"));
            }
        }
    }

    private static string[] WriteInputs(string directory, int[] sizes)
    {
        var files = new string[sizes.Length];
        int id = 0;
        for (int file = 0; file < files.Length; file++)
        {
            files[file] = Path.Combine(directory, $"part-{file}.csv");
            using var output = new StreamWriter(files[file]);
            output.Write("Id,Name,Metric,Category\n");
            for (int row = 0; row < sizes[file]; row++, id++)
                output.Write(FormattableString.Invariant($"{id},\"name {id % 101}, café\",{id % 1000},group-{id % 11}\n"));
        }
        return files;
    }

    private static async Task Validate(IAsyncEnumerable<CsvArrowBatch> batches, string[] files, int[] sizes,
        string[] projection, bool ordered, CsvRowSource?[] locations)
    {
        var next = new int[files.Length];
        var starts = sizes.Select((_, file) => sizes.Take(file).Sum()).ToArray();
        int delivered = 0;
        await foreach (var owner in batches)
        {
            using var batch = owner;
            var data = batch.Batch;
            if (data.Length != Math.Min(BatchSize, locations.Length - delivered) || data.Length != batch.Sources.Length
                || !projection.SequenceEqual(data.Schema.FieldsList.Select(field => field.Name)))
                throw new InvalidDataException("Unexpected Arrow batch shape.");

            for (int row = 0; row < data.Length; row++, delivered++)
            {
                var location = batch.Sources.Span[row];
                int file = location.InputIndex;
                if ((uint)file >= (uint)files.Length || location.FileName != files[file]
                    || location.RecordNumber != ++next[file] || location.Position?.PhysicalLine != next[file] + 1)
                    throw new InvalidDataException("Unexpected CSV source metadata.");

                int id = starts[file] + next[file] - 1;
                if (locations[id] is not null || (ordered && id != delivered))
                    throw new InvalidDataException("Unexpected Arrow row order.");
                ValidateRow(data, row, id);
                locations[id] = location;
            }
        }

        if (!next.SequenceEqual(sizes))
            throw new InvalidDataException("Unexpected CSV input row count.");
    }

    private static void ValidateRow(RecordBatch data, int row, int id)
    {
        if (((Int32Array)data.Column(0)).GetValue(row) != id
            || ((StringArray)data.Column(1)).GetString(row) != $"name {id % 101}, café")
            throw new InvalidDataException("Unexpected Arrow row data.");

        if (data.ColumnCount == 4 && (((Int32Array)data.Column(2)).GetValue(row) != id % 1000
            || ((StringArray)data.Column(3)).GetString(row) != $"group-{id % 11}"))
            throw new InvalidDataException("Unexpected Arrow row data.");
    }

    private static async Task<Sample> Measure(IAsyncEnumerable<CsvArrowBatch> batches, int expectedRows)
    {
        long before = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();
        TimeSpan first = default;
        int rows = 0;
        await foreach (var batch in batches)
        {
            using (batch)
            {
                if (rows == 0)
                    first = Stopwatch.GetElapsedTime(start);
                rows += batch.Batch.Length;
            }
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        if (rows != expectedRows)
            throw new InvalidDataException("Unexpected Arrow row count.");
        return new(rows / elapsed.TotalSeconds, first.TotalMilliseconds, allocated);
    }

    private static double Median(IEnumerable<double> values) => values.Order().ElementAt(Trials / 2);

    private readonly record struct Sample(double RowsPerSecond, double FirstBatchMs, long ManagedBytes);
}
