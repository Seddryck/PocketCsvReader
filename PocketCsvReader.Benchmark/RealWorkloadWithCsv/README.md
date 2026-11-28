# Real workload with CSV

Each case uses one deterministic, in-memory CSV with a header and 50,000 records. Seeded Bogus data supplies exactly 3,500 distinct first-and-last-name pairs. Every pair appears, with repeated pairs shuffled throughout the fixture. The first two scenarios encode the same records as UTF-8 without a byte order mark and as little-endian UTF-16 with a byte order mark. The third uses UTF-8 and changes University of California, Berkeley to University of California, "Berkeley". The CSV writes that field as `"University of California, ""Berkeley"""`. The fourth uses the original UTF-8 records and joins the parsed first and last names with one space per row. The fifth uses the original UTF-8 records and parses the quarter as a Chrononuensis YearQuarter. Each benchmark opens a fresh stream over the same bytes and reads every field. The university, first name, and last name are strings. The first four scenarios also read the quarter as a string. The score is a decimal, the credits are a short, and the registration date is a DateOnly.

The comparison uses PocketCsvReader as the baseline and also runs Sep, Sylvan.Data.Csv, CsvHelper, SoftCircuits.CsvParser, and TinyCsvParser. SoftCircuits returns strings, so the benchmark converts its score, credits, and date. TinyCsvParser maps each row to a typed object, so its measured allocations include that object.

PocketCsvReader uses a buffer size of 65 × 1024, disables read-ahead, and enables per-reader string pooling. It uses the native UTF-8 pool for the UTF-8 scenarios and a character string pool for UTF-16. Escape decoding is enabled only in the quoted-university scenario. CsvHelper enables per-column string pooling in every scenario.

Setup generates the dataset and verifies all seven field values in every row. It also verifies the joined name in the fourth scenario. BenchmarkDotNet reports elapsed time and managed allocations per pass through the data.

This comparison targets .NET 10. Run it from the repository root:

```powershell
dotnet run --project PocketCsvReader.Benchmark -c Release -f net10.0 -- --filter '*RealWorkloadWithCsvBenchmark*'
```

## Parquet comparison

This comparison uses the same 50,000 rows and seven typed fields as the original RealCsv UTF-8 case. The CSV reader uses the default parser settings with headers enabled. The Parquet prototype uses ParquetSharp 25.0.1 and reads a Snappy-compressed file with one row group and the writer's default dictionary settings. Setup constructs both inputs and verifies every value before timing. Each timed pass opens a new reader over an in-memory input and consumes all seven fields.

```powershell
dotnet run --project PocketCsvReader.Benchmark -c Release -f net10.0 -- --filter '*ParquetRealCsvBenchmark*'
```

Measured on November 28, 2026 using BenchmarkDotNet 0.15.8, .NET 10.0.15, Windows 11 x64, and an Intel Core Ultra 9 275HX.

| Reader | Mean per 50,000 rows | StdDev | Throughput | Managed allocations per pass | Input size |
| --- | ---: | ---: | ---: | ---: | ---: |
| CSV, untuned UTF-8 | 23.03 ms | 0.21 ms | 2.17M rows/s | 8.74 MiB | 3,288,084 bytes |
| Parquet, Snappy | 14.91 ms | 0.26 ms | 3.35M rows/s | 7.58 MiB | 362,961 bytes |

Parquet delivered 1.54× the throughput and its input was 89% smaller. It also triggered about 359 Gen 2 collections per 1,000 passes, compared with zero for CSV during the measured run. The prototype buffers all selected columns for the current row group. Managed allocations measure allocation volume, with native allocations and peak memory outside the measurement. These timings cover reading and decoding from memory. Input generation, conversion, and disk I/O are outside the timed region.
