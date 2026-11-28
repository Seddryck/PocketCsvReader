# Avro reader benchmark

The benchmark compares managed Apache Avro 1.12.2 with the public PocketCsvReader APIs backed by Rust arrow-avro 60.2.0. It uses 500,000 generated rows with six fields, including UTF-8 and nullable strings. Both readers consume identical Avro Object Container File bytes from memory. Input generation and file I/O are outside the timing.

The Arrow workload builds or imports all six columns in batches of up to 65,536 rows. It verifies all output values before timing. The row workloads consume either the ID or the ID and a string through typed accessors. The managed row path reads the reusable GenericRecord directly. The native row path calls ToDataReader. Both row paths verify row counts and checksums on every trial. They decode all six fields.

## Results

Windows x64, Intel Core Ultra 9 275HX, .NET 10.0.15 with workstation GC, and Release builds. Each cell reports the pooled median of 27 scans from three separate processes. Each process warmed up both readers four times, then alternated the execution order.

| Workload | Codec | Managed | Native | Speedup |
|---|---|---:|---:|---:|
| Arrow batches | None | 115.74 ms | 35.25 ms | 3.28× |
| Arrow batches | Deflate | 205.35 ms | 53.62 ms | 3.83× |
| Numeric row | None | 73.46 ms | 40.25 ms | 1.83× |
| Numeric row | Deflate | 259.23 ms | 57.68 ms | 4.49× |
| Numeric and string row | None | 70.50 ms | 68.42 ms | 1.03× |
| Numeric and string row | Deflate | 271.02 ms | 73.27 ms | 3.70× |

The native Arrow run allocated about 0.03 MiB on the managed thread per scan, versus 170.50 MiB uncompressed and 259.97 MiB with Deflate for the managed reader. The native numeric scan allocated about 0.03–0.04 MiB. Reading one string per row raised the native allocation to 26.73 MiB. These figures exclude native allocations.

## Reproduce

Build with the Windows source prerequisites in the Avro package readme. Omit the two arguments to scan all cases, or run a codec and workload in separate processes as in the table. The codecs are `null` and `deflate`. Workloads are `arrow`, `numeric`, and `text`.

```powershell
dotnet run --project benchmarks/AvroComparison -c Release -- deflate arrow
```
