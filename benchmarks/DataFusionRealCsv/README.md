# DataFusion RealCsv benchmark

The harness uses the repository's seeded 50,000-row RealCsv enrollment fixture. It writes one flat CSV with a shard column and five Hive-style CSVs with 10,000 rows each. Both layouts contain the same enrollments. DataFusion runs this query against each configuration.

```sql
SELECT COUNT(*) AS matches, SUM(credits) AS total_credits
FROM enrollments
WHERE shard = 'p2'
  AND quarter = '2025-Q2'
  AND university = 'Université libre de Bruxelles'
  AND credits >= 30
```

Every execution returned **112 matching rows and 12,592 total credits**. In shard `p2`, the two equality conditions matched 130 candidates before the credit filter.

## Results

The table reports median and 10th–90th percentile wall-clock query times in milliseconds. Lower is better.

| Query path | 1 target partition, median | 1 target partition, p10–p90 | 24 target partitions, median | 24 target partitions, p10–p90 |
| --- | ---: | ---: | ---: | ---: |
| Native DataFusion CSV | 10.68 | 10.00–11.86 | 10.19 | 9.70–10.97 |
| Basic PocketCsvReader scan | 81.13 | 78.17–86.69 | 78.55 | 77.29–80.37 |
| Partition pruning only | 17.29 | 15.85–18.83 | 16.79 | 15.81–18.06 |
| Partition pruning + row filtering | 7.82 | 6.62–13.42 | 9.51 | 6.74–12.99 |
| Partition pruning + row filtering + bitmap index | 5.42 | 4.42–7.76 | 6.50 | 4.54–7.78 |

Partition pruning reduced median latency roughly 4.7× compared with the basic PocketCsvReader scan. Adding bitmap lookup to the row-filtered path reduced its median by 31–32%. With all three pushdowns, the median was 1.97× as fast as native DataFusion CSV at one target partition and 1.57× as fast at 24.

Building all five sidecars took 119–127 ms across the three runs. The sidecars occupied 772,266 bytes in total. The selected shard was 657,950 bytes and its sidecar was 154,410 bytes. These query timings apply to this selective workload.

## Method

- Native DataFusion used its built-in CSV reader on the full file with an explicit schema. The basic PocketCsvReader provider read the same file and sent all configured columns to DataFusion for filtering.
- Partition pruning alone used the provider's Hive metadata to select `p2`, with a benchmark adapter supplying the shard comparison from the fixed query. DataFusion evaluated the CSV-column filters. Both of the remaining cases used the production provider to receive the shard and row predicates from DataFusion. They also used provider-side Arrow projection.
- The bitmap case indexed `quarter` and `university` in each shard. The provider opened only the selected shard and looked up matching row locations before applying the other pushed comparisons.
- Timed work started with SQL planning and ended with reading the aggregated result. Fixture generation, table registration, index builds, and result validation ran outside the timer. The harness executed 12 warmups per case per process and rotated and reversed the order of timed cases.
- Measurements used Release builds targeting .NET 10 on Windows x64 with an Intel Core Ultra 9 275HX, the Apache.DataFusion C# binding and native package version 0.2.1, and PocketCsvReader commit `3b8e5ca`. Each case has 80 samples at one target partition from two fresh processes and 40 samples at 24 target partitions from one process.

Raw measurements are available for the [first one-partition run](samples-1.csv), [second one-partition run](samples-1-repeat.csv), and [24-partition run](samples-24.csv).

## Reproduce

Run these commands from the repository root with the .NET 10 SDK. The project restores the native DataFusion package for the SDK platform.

```shell
dotnet run --project benchmarks/DataFusionRealCsv/DataFusionRealCsvBenchmark.csproj -c Release -- benchmarks/DataFusionRealCsv/bin/samples-1-rerun.csv 1
dotnet run --project benchmarks/DataFusionRealCsv/DataFusionRealCsvBenchmark.csproj -c Release -- benchmarks/DataFusionRealCsv/bin/samples-1-repeat-rerun.csv 1
dotnet run --project benchmarks/DataFusionRealCsv/DataFusionRealCsvBenchmark.csproj -c Release -- benchmarks/DataFusionRealCsv/bin/samples-24-rerun.csv 24
```

Each command prints per-case statistics and writes 40 timing samples per case. Pool the two one-partition files to reproduce the sample count in the table.
