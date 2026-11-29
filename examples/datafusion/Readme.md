# Query PocketCsvReader CSV data with Apache DataFusion

This standalone .NET example registers CSV inputs with DataFusion's `StreamingTableProvider`. Each scan gets its own `IArrowArrayStream`, which opens the CSV files on demand through PocketCsvReader's `ToArrowStreamAsync`. DataFusion pulls Arrow batches across the Arrow C Data Interface. There are no intermediate IPC files.

## Run the example

Use the .NET 10 SDK. From this directory, run the command below to join two sales files with a customer table.

```shell
dotnet run --project PocketCsvDataFusion.csproj -- sales-by-customer.sql --table sales "customer_id:int64,amount:decimal" lf sales-east.csv sales-west.csv --table customers "customer_id:int64,customer_name:string,country:string" lf customers.csv
```

| customer_name | orders | total_amount |
| --- | ---: | ---: |
| Northwind | 1 | 99.00 |
| Ada, Inc. | 3 | 40.00 |

The project restores the DataFusion C# binding and its native runtime package for the SDK's platform. See the [binding's native package list](https://packages.nuget.org/packages/Apache.DataFusion/0.2.1#readme-body-tab) for supported platforms.

## Query your own files

Pass a UTF-8 SQL file followed by one or more `--table <name> <header:type,...> <lf|crlf> <input.csv> [input.csv ...]` groups. Use lowercase SQL identifiers for table names. Inputs are comma-delimited and use headers. Supported types are `string`, `int64`, and `decimal`. Files in a table share the named schema and line ending. Columns can appear in different orders. Header-only and zero-byte files contribute zero rows. The command displays up to 20 result rows.

DataFusion applies SQL filters and projections after receiving the Arrow batches. PocketCsvReader reads the configured columns in batches of up to 4,096 rows.
