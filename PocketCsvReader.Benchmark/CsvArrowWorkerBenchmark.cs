using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Apache.Arrow;
using PocketCsvReader.Arrow;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Benchmark;

internal static class CsvArrowWorkerBenchmark
{
    private const int FileCount = 4;
    private const int RowsPerFile = 32_768;
    private const int BatchSize = 1_024;
    private const int Measurements = 7;

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("pocketcsv-arrow-workers-");
        try
        {
            var files = WriteInputs(directory.FullName);
            Console.WriteLine("projection,workers,trial,path,rows,batches,rows_per_second,first_batch_ms,allocated_bytes");
            foreach (var narrow in new[] { true, false })
            {
                var workerReader = CreateReader(1, narrow);
                foreach (var workers in new[] { 1, 2, 4 })
                {
                    var consumerReader = CreateReader(workers, narrow);
                    IAsyncEnumerable<CsvArrowBatch> Consumer() => consumerReader.ToArrowBatchesAsync(files, BatchSize);
                    IAsyncEnumerable<CsvArrowBatch> Workers() => BuildOnWorkers(workerReader, files, workers);
                    await ValidateAsync(Consumer(), files, narrow);
                    await ValidateAsync(Workers(), files, narrow);
                    await MeasureAsync(Consumer());
                    await MeasureAsync(Workers());

                    for (var trial = 1; trial <= Measurements; trial++)
                    {
                        if (trial % 2 == 0)
                        {
                            Report(narrow, workers, trial, "worker", await MeasureAsync(Workers()));
                            Report(narrow, workers, trial, "consumer", await MeasureAsync(Consumer()));
                        }
                        else
                        {
                            Report(narrow, workers, trial, "consumer", await MeasureAsync(Consumer()));
                            Report(narrow, workers, trial, "worker", await MeasureAsync(Workers()));
                        }
                    }
                }
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static CsvReader CreateReader(int workers, bool narrow)
    {
        var builder = new CsvReaderBuilder()
            .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
            .WithStreamInitialization(StreamInitializationOptions.Utf8)
            .WithSchema(s => s.Indexed().WithField<int>().WithField<string>().WithField<int>().WithField<string>())
            .WithBatchParallelism(workers, preserveInputOrder: false);
        if (narrow)
            builder.WithProjection("Id", "Name");
        return builder.Build();
    }

    private static string[] WriteInputs(string directory)
    {
        var files = new string[FileCount];
        for (var file = 0; file < files.Length; file++)
        {
            files[file] = Path.Combine(directory, $"part-{file}.csv");
            using var output = new StreamWriter(files[file]);
            output.Write("Id,Name,Metric,Category\n");
            for (var row = 0; row < RowsPerFile; row++)
            {
                var id = (file * RowsPerFile) + row;
                output.Write(string.Create(CultureInfo.InvariantCulture,
                    $"{id},\"name {id % 101}, café\",{id % 1000},group-{id % 11}\n"));
            }
        }
        return files;
    }

    private static async IAsyncEnumerable<CsvArrowBatch> BuildOnWorkers(
        CsvReader reader, string[] files, int workers)
    {
        // One sequential Arrow reader per input. The queue bounds completed batches in flight.
        var queue = Channel.CreateBounded<CsvArrowBatch>(workers);
        using var stop = new CancellationTokenSource();
        var producer = ProduceAsync();
        try
        {
            await foreach (var batch in queue.Reader.ReadAllAsync())
                yield return batch;
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await producer;
            }
            finally
            {
                while (queue.Reader.TryRead(out var pending))
                    pending.Dispose();
            }
        }

        async Task ProduceAsync()
        {
            try
            {
                await Parallel.ForEachAsync(files, new ParallelOptions
                {
                    MaxDegreeOfParallelism = workers,
                    CancellationToken = stop.Token,
                }, async (file, token) =>
                {
                    await foreach (var batch in reader.ToArrowBatchesAsync([file], BatchSize, token))
                    {
                        try
                        {
                            await queue.Writer.WriteAsync(batch, token);
                        }
                        catch
                        {
                            batch.Dispose();
                            throw;
                        }
                    }
                });
                queue.Writer.TryComplete();
            }
            catch (Exception error)
            {
                queue.Writer.TryComplete(error);
            }
        }
    }

    private static async Task ValidateAsync(IAsyncEnumerable<CsvArrowBatch> source, string[] files, bool narrow)
    {
        var nextRow = new int[files.Length];
        await foreach (var owned in source)
        {
            using var batch = owned;
            var columns = batch.Batch;
            if (columns.ColumnCount != (narrow ? 2 : 4) || batch.Sources.Length != columns.Length)
                throw new InvalidDataException("Unexpected Arrow batch shape.");

            var ids = (Int32Array)columns.Column(0);
            var names = (StringArray)columns.Column(1);
            for (var row = 0; row < columns.Length; row++)
            {
                var location = batch.Sources.Span[row];
                var file = System.Array.IndexOf(files, location.FileName);
                if (file < 0 || ++nextRow[file] != location.RecordNumber)
                    throw new InvalidDataException("Rows were lost, duplicated, or reordered within an input.");

                var id = (file * RowsPerFile) + nextRow[file] - 1;
                if (ids.GetValue(row) != id || names.GetString(row) != $"name {id % 101}, café"
                    || (!narrow && (((Int32Array)columns.Column(2)).GetValue(row) != id % 1000
                        || ((StringArray)columns.Column(3)).GetString(row) != $"group-{id % 11}")))
                    throw new InvalidDataException("An Arrow batch contained unexpected values.");
            }
        }

        if (nextRow.Any(count => count != RowsPerFile))
            throw new InvalidDataException("An input had an unexpected row count.");
    }

    private static async Task<Sample> MeasureAsync(IAsyncEnumerable<CsvArrowBatch> source)
    {
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        var rows = 0;
        var batches = 0;
        var firstBatch = TimeSpan.Zero;
        await foreach (var owned in source)
        {
            using var batch = owned;
            if (batches++ == 0)
                firstBatch = Stopwatch.GetElapsedTime(start);
            rows += batch.Batch.Length;
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        if (rows != FileCount * RowsPerFile || batches != rows / BatchSize)
            throw new InvalidDataException("Unexpected row or batch count during measurement.");
        return new(rows, batches, rows / elapsed.TotalSeconds, firstBatch.TotalMilliseconds, allocated);
    }

    private static void Report(bool narrow, int workers, int trial, string path, Sample sample)
    {
        var projection = narrow ? "two-columns" : "four-columns";
        Console.WriteLine(FormattableString.Invariant(
            $"{projection},{workers},{trial},{path},{sample.Rows},{sample.Batches},{sample.RowsPerSecond:F0},{sample.FirstBatchMs:F3},{sample.AllocatedBytes}"));
    }

    private readonly record struct Sample(int Rows, int Batches, double RowsPerSecond, double FirstBatchMs, long AllocatedBytes);
}
