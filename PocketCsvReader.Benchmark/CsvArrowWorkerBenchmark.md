# Building Arrow batches on CSV workers

```powershell
dotnet run --project PocketCsvReader.Benchmark -c Release -f net10.0 -- --csv-arrow-worker-matrix
```

The benchmark compares two asynchronous paths over four local UTF-8 CSV files with 32,768 rows each. Both paths produce 128 disposable Arrow batches of 1,024 rows. The two-column projection returns an integer and a quoted string containing a comma and non-ASCII text. The four-column case includes another integer and string.

- **Consumer conversion** uses the existing multi-file Arrow API. With more than one worker, CSV workers copy rows to the handoff buffer, then the consumer converts them into Arrow arrays.
- **Worker conversion** uses one existing sequential CSV-to-Arrow reader per file and a bounded channel to deliver finished Arrow batches. Each worker consumes borrowed CSV data before advancing the parser and transfers ownership of the completed batch to the consumer. The queue bounds the number of completed batches it retains and disposes any undelivered batches on shutdown.

The benchmark covers unordered delivery across files, with order preserved within each file. Before timing each configuration, it checks every Arrow value and the source filename and record number. The prototype uses a separate benchmark scheduler and per-file readers, so its source input index is local to each reader. The comparison measures the complete pipelines, including their different scheduling and handoff costs.

## Results

Medians of 14 trials per configuration across two fresh processes on Windows x64, .NET 10 and Intel Core Ultra 9 275HX. Each process warms both paths and alternates their trial order. File generation and value validation are outside the timed region. Allocation uses the process-wide managed allocation counter to include work on all threads. The timing covers cached local files and the async reader, through disposal of every batch.

| Projection | Workers | Consumer M rows/s | Worker M rows/s | Throughput ratio | First batch ms, consumer / worker | Allocated MiB, consumer / worker |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Two columns | 1 | 2.32 | 2.56 | 1.10× | 1.13 / 0.91 | 21.06 / 16.94 |
| Two columns | 2 | 2.28 | 4.87 | 2.13× | 1.04 / 0.96 | 17.98 / 16.94 |
| Two columns | 4 | 2.11 | 9.21 | 4.37× | 1.31 / 1.03 | 18.00 / 16.94 |
| Four columns | 1 | 1.39 | 1.80 | 1.30× | 1.04 / 1.05 | 30.20 / 22.32 |
| Four columns | 2 | 2.22 | 3.50 | 1.58× | 0.95 / 0.99 | 22.71 / 22.32 |
| Four columns | 4 | 2.13 | 6.52 | 3.06× | 1.00 / 1.06 | 22.72 / 22.33 |

At four workers, the per-process throughput ratios ranged from 3.98× to 4.47× for two columns and 2.95× to 2.96× for four columns. The four-column case spent more time on each batch, but the first batch still arrived at about 1 ms in both paths. These results cover balanced files and fixed projections. A production implementation would need to validate ordered delivery, uneven and partially filled batches, and profiles whose row operations depend on delivery order.

[First run](CsvArrowWorkerBenchmark.measured.csv) · [Second run](CsvArrowWorkerBenchmark.repeat.csv)
