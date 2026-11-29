# Query PocketCsvReader CSV data with Apache DataFusion

This standalone prototype opens each CSV with PocketCsvReader's shared `ToArrowStreamAsync` extension. The exporter reads the schema from the Arrow stream, writes its batches to an Arrow IPC file, and DataFusion registers that file as a SQL table. The sample combines two sales files into one table and joins it to a customer table.

## Run the example

Use the .NET 10 SDK and Python 3.12 with [uv](https://docs.astral.sh/uv/). Run these commands from this directory in a fresh checkout.

```shell
dotnet run --project CsvToArrow.csproj -- sales.arrow "customer_id:int64,amount:decimal" lf sales-east.csv sales-west.csv
dotnet run --project CsvToArrow.csproj -- customers.arrow "customer_id:int64,customer_name:string,country:string" lf customers.csv
uv run --python 3.12 --with datafusion==55.0.0 python query.py sales-by-customer.sql sales=sales.arrow customers=customers.arrow
```

| customer_name | orders | total_amount |
| --- | ---: | ---: |
| Northwind | 1 | 99.00 |
| Ada, Inc. | 3 | 40.00 |

## Query your own files

Pass the exporter an output filename ending in `.arrow`, a comma-separated list of `header:type` entries, a line ending (`lf` or `crlf`), and one or more comma-delimited CSV files with headers. Supported types are `string`, `int64`, and `decimal`. Files in a table use the same named schema and line ending. Columns can appear in different orders. The exporter creates a new output file, so choose a fresh filename when exporting again.

A header-only CSV produces an empty table with the configured column types. Empty files can be included as long as at least one file has a header.

Pass the query script a file containing one SQL statement and one `table_name=path.arrow` argument per table. Use lowercase SQL identifiers for the table names. The script displays the first 20 result rows.

CSV parsing runs before SQL execution and writes an intermediate file per table. Filters and projections in SQL operate on Arrow data. Delete the generated `.arrow` files when finished.

See the [Apache DataFusion Python API](https://datafusion.apache.org/python/autoapi/datafusion/context/index.html#datafusion.context.SessionContext.register_arrow) and [Apache Arrow .NET writer API](https://arrow.apache.org/dotnet/current/api/Apache.Arrow.Ipc.ArrowFileWriter.html).
