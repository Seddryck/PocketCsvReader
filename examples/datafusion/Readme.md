# Query PocketCsvReader CSV data with Apache DataFusion

This standalone .NET example registers CSV inputs with DataFusion's `StreamingTableProvider`. Each scan gets its own `IArrowArrayStream`, which opens the CSV files on demand through PocketCsvReader's `ToArrowStreamAsync`. DataFusion pulls Arrow batches across the Arrow C Data Interface. There are no intermediate IPC files.

## Run the example

Use the .NET 10 SDK. From this directory, run the command below to join two sales files with a customer table.

```shell
dotnet run --project PocketCsvDataFusion.csproj -- sales-by-customer.sql --hive-table sales "customer_id:int64,amount:decimal" lf sales region --table customers "customer_id:int64,customer_name:string,country:string" lf customers.csv
```

| customer_name | orders | total_amount |
| --- | ---: | ---: |
| Northwind | 1 | 99.00 |
| Ada, Inc. | 3 | 40.00 |

The project restores the DataFusion C# binding and its native runtime package for the SDK's platform. See the [binding's native package list](https://packages.nuget.org/packages/Apache.DataFusion/0.2.1#readme-body-tab) for supported platforms.

## Query your own files

Pass a UTF-8 SQL file followed by one or more `--table <name> <header:type,...> <lf|crlf> <input.csv> [input.csv ...]` groups. Use lowercase SQL identifiers for table names. Inputs are comma-delimited and use headers. Supported types are `string`, `int64`, and `decimal`. Files in a table share the named schema and line ending. Columns can appear in different orders. Header-only and zero-byte files contribute zero rows. The command displays up to 20 result rows.

For both `--table` and `--hive-table`, PocketCsvReader applies pushed CSV-column comparisons as it reads each row. Rejected rows do not reach Arrow conversion. DataFusion evaluates expressions it does not pass to the provider, such as `LIKE` and `IS NULL`.

## Query a partitioned table

Use `--hive-table <name> <header:type,...> <lf|crlf> <root> <partition-column,...>` to discover CSV files under a Hive-style directory tree. The partition columns are SQL strings populated from directory segments such as `region=west`. Missing partition values are SQL NULL. Partition column names must differ from the CSV column names.

```shell
dotnet run --project PocketCsvDataFusion.csproj -- sales-by-region.sql --hive-table sales "customer_id:int64,amount:decimal" lf sales region
```

The query returns two orders totaling `111.50` for `west`. DataFusion pushes the region comparison into the provider, which leaves the east CSV unopened. PocketCsvReader applies the pushed customer comparison to rows in the west CSV. Each stream reads batches of up to 4,096 rows.

Run `pwsh -File Test-PartitionPushdown.ps1` to check partition pruning, row filtering before Arrow conversion, and count-only scans.

## Use a bitmap index

Append `--bitmap <column,...>` to a `--table` or `--hive-table` group. Choose `string` or `int64` CSV columns. Build the sidecars explicitly, then pass the same table configuration and ordered keys when querying.

```shell
dotnet run --project PocketCsvDataFusion.csproj -- --build-indexes --hive-table sales "customer_id:int64,amount:decimal" lf sales region --bitmap customer_id
dotnet run --project PocketCsvDataFusion.csproj -- sales-by-id.sql --hive-table sales "customer_id:int64,amount:decimal" lf sales region --bitmap customer_id
```

The build command writes an `orders.csv.bitmap.idx` beside each nonempty input. The sample returns the `12.50` order for customer `1` in the west partition. The provider prunes partitions first, seeks to matching rows for pushed equality predicates on indexed columns, and applies the other pushed comparisons during row reads.

Queries scan sequentially when a sidecar is missing or the reader cannot use an index. A stale, corrupt, or incompatible sidecar produces an error when consulted. Rebuild the indexes after changing CSV data or index definitions.

Run `pwsh -File Test-IndexPushdown.ps1` to verify indexed results, fallback, and sidecar validation.

## RealCsv benchmark

The [five-way RealCsv comparison](../../benchmarks/DataFusionRealCsv/README.md) includes the runnable harness, query timings, and raw samples.
