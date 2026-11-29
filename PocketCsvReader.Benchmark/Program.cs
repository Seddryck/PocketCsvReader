using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;

namespace PocketCsvReader.Benchmark;
public class Program
{
    private static readonly Dictionary<string, Action> MatrixCommands = new(StringComparer.Ordinal)
    {
        ["--csv-arrow-worker-matrix"] = CsvArrowWorkerBenchmark.Run,
        ["--parallel-csv-batch-matrix"] = ParallelCsvBatchBenchmark.Run,
        ["--parallel-csv-batch-uneven"] = ParallelCsvBatchBenchmark.RunUneven,
        ["--parallel-csv-batch-skew"] = ParallelCsvBatchBenchmark.RunOrderedSkew,
        ["--arrow-batch-timing"] = () => ArrowBatchTiming.RunMatrixAsync().GetAwaiter().GetResult(),
        ["--arrow-utf8-strings"] = ArrowUtf8Strings.Run,
        ["--reader-filtering-matrix"] = ReaderFiltering.RunMatrix,
        ["--lazy-json-matrix"] = LazyJsonDecodingComparison.RunMatrix,
        ["--json-allocation-matrix"] = JsonAllocationComparison.RunMatrix,
        ["--keyvalue-buffering-matrix"] = KeyValueBuffering.RunMatrix,
        ["--labeled-layout-matrix"] = LabeledLayoutBenchmarks.RunMatrix,
        ["--position-tracking-matrix"] = PositionTracking.RunMatrix,
        ["--sparse-index"] = SparseIndexBenchmark.Run,
        ["--zone-map"] = ZoneMapBenchmark.Run,
        ["--csv-index-comparison"] = CsvIndexComparison.Run,
        ["--csv-index-comparison-100x"] = CsvIndexComparison.Run100X,
    };

    public static void Main(string[] args)
    {
        if (args is ["--labeled-reader-throughput", "scan", string format])
        {
            LabeledReaderThroughput.RunScan(format);
            return;
        }

        if (args is ["--labeled-reader-throughput", string mode])
        {
            LabeledReaderThroughput.Run(mode);
            return;
        }

        if (args is [string command] && MatrixCommands.TryGetValue(command, out var run))
        {
            run();
            return;
        }

        if (args.Length > 0)
        {
            BenchmarkSwitcher.FromTypes(
            [
                typeof(LazyJsonDecodingComparison),
                typeof(JsonAllocationComparison),
                typeof(CustomParsing),
                typeof(CustomParserBoxing),
                typeof(ChrononuensisParsing),
                typeof(Utf8Input),
                typeof(Utf8FloatingPoint),
                typeof(PositionTracking),
                typeof(CharacterRecordParsing),
                typeof(CommonLogComparison),
                typeof(WebLogBuffering),
                typeof(FixedWidthBuffering),
#if NET10_0
                typeof(RealWorkloadWithCsv.RealWorkloadWithCsvBenchmark),
                typeof(RealWorkloadWithCsv.ParquetRealCsvBenchmark),
                typeof(RealWorkloadWithCsv.ParquetArrowRealCsvBenchmark),
#endif
            ]).Run(args,
                ManualConfig.Create(DefaultConfig.Instance).AddJob(Job.Default.DontEnforcePowerPlan().AsDefault()));
        }
        else
        {
            BenchmarkRunner.Run<ToDataReader>();
        }
    }
}
