---
title: Choose an output model
tags: [usage]
---

Choose the row shape and lifetime you need before choosing an optimization. Most readers expose shared output APIs, but CSV's span-based object mapper and its `ToAsync<T>` API differ from data-reader mappers on extension readers.

## Compare outputs

| API | Contents | Streaming | Who disposes the row reader |
| --- | --- | --- | --- |
| `ToDataReader` | Current row, typed/raw getters | Yes | The caller disposes the returned reader. |
| `ToDbDataReader` | Standard ADO.NET row reader | Yes, with provider-specific async behavior | The caller disposes the returned reader. |
| `To<T>` | Constructor-mapped or custom-mapped objects | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToAsync<T>` | Async mapped objects | Yes | The async enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToArrayString` | `string?[]` in current field order | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToObjectArrays` | `object?[]`, parsed values | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToDictionaries` | Read-only string-keyed parsed values | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToDynamic` | `ExpandoObject` with parsed members | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToDataTable` | Complete in-memory table | No | The method disposes it before returning the table. |

The output determines when the row reader is disposed. Input ownership follows the overload or source. With `ReaderSource`, the same rules apply to every output above and to Arrow outputs. The reader owns files and factory-created streams. A caller-supplied stream or text reader stays open by default. Use `leaveOpen: false` to transfer ownership when the reader acquires it. Disposing an ADO.NET adapter also disposes its underlying row reader. See [stream lifetimes](../stream-lifetimes/) for legacy overload defaults and [migrate before 3.0](../input-sources/#migrate-legacy-overloads-before-30) for equivalent `ReaderSource` calls.

`ToDataTable` defaults to string columns, with an integer column for generated CSV row numbers. For CSV files and streams, pass `columnTypes: DataTableColumnTypes.Schema` to load configured types and parsed values. Undeclared columns are strings, nullable fields use their underlying CLR type, and null values are stored as `DBNull.Value`. Schema mode creates columns from the CSV header even when there are no data rows. See [stream lifetimes](../stream-lifetimes/) for lazy versus eager creation and early exits.

## Shared outputs through IRowReader

Use `IRowReader` when the caller can work with several formats through the same API. A configured reader opens a forward-only `DbDataReader` from a [ReaderSource](../input-sources/). The same row mapping and materialization extensions then work across formats.

<!-- example: shared-row-reader -->
```csharp
using PocketCsvReader;
using PocketCsvReader.Ndjson.Configuration;

IRowReader reader = new NdjsonReaderBuilder().Build();
var source = ReaderSource.Text("{\"name\":\"Ada\"}\n");
foreach (var name in reader.MapRows(source, row => row.GetString(0)))
    Console.WriteLine(name);
```

<!-- output: shared-row-reader -->
```text
Ada
```

| Reader families | Row reader | Typed mapping | Arrays, dictionaries, and dynamic | DataTable | Arrow from rows |
| --- | --- | --- | --- | --- | --- |
| CSV, fixed-width, JSON/JSONC, JSON tables, NDJSON, Markdown, Logfmt/LTSV, Common/Combined/W3C, CEF/LEEF | ADO.NET | `To<T>`, `ToAsync<T>`, `MapRows`, `MapRowsAsync` | Sync | Text columns, with the CSV row-number exception | Streams and batches |
| EXIF metadata | ADO.NET | Same shared outputs | Sync | Text columns | Streams and batches |
| Avro and Parquet | ADO.NET | Same shared outputs | Sync | Text columns | Streams and batches for supported row types |

The shaped enumerables stream independently owned rows. A mapping callback receives the live row, so copy any values you need after advancing. The default `To<T>` and `ToAsync<T>` use a public constructor whose parameters match the number and order of fields. A callback can select or convert fields explicitly. String outputs format typed scalar values from ADO.NET providers using the invariant culture and represent byte arrays as base64. Flat-file string outputs retain their existing field text behavior.

Async mapping and Arrow conversion use the underlying reader's `ReadAsync`. Avro and Parquet currently open their shared ADO.NET path synchronously. Use their native async Arrow outputs when you need asynchronous input opening. The shared table and Arrow stream outputs take a single input. Shared row sequences and Arrow batches follow the reader's input cardinality, and the Arrow adapter rejects changing layouts and unsupported column types.

CSV's span-based mapping and Avro and Parquet's native Arrow APIs remain available. [Arrow integration JSON and ClickHouse columnar JSON](../columnar-json/) and [NetCDF CDL](../netcdf-cdl/) continue to offer their format-specific Arrow APIs.

## Parsed rows

<!-- example: parsed-rows -->
```csharp
using System.Text;
using PocketCsvReader;
using PocketCsvReader.Configuration;

var csv = new CsvReaderBuilder()
    .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
    .WithSchema(s => s.Named().WithField<int>("Id").WithField<string>("Name"))
    .Build();
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Id,Name\n1,Ada\n"));
foreach (var row in csv.ToDictionaries(ReaderSource.From(stream, leaveOpen: true)))
    Console.WriteLine($"{row["Id"].GetType().Name}: {row["Name"]}");
```

<!-- output: parsed-rows -->
```text
Int32: Ada
```

Use `ToObjectArrays` for the same parsed values by position, `ToArrayString` for strings, or `ToDynamic` for member access. Fields without an explicit type remain text. Parsed arrays/dictionaries/dynamic rows normalize database nulls to C# null; empty strings remain empty unless the format's configured value handling changes them.

## Names, shapes, and duplicate fields

Dictionaries use ordinal, case-sensitive keys. Duplicate names throw `InvalidDataException`; dynamic rows throw `DuplicateNameException`. Positional arrays preserve duplicate columns. Tables reject duplicate column names through their column collection. These distinctions avoid silently overwriting values.

For labeled formats, each dictionary or array reflects that current record's field count and order. Do not cache ordinals across changing shapes. Tabular consumers require a consistent shape. When data rows are present, `ToDataTable` establishes columns from the first record. Incomplete and extra CSV fields retain the underlying reader's width behavior; materializers do not universally pad missing values.

Returned row arrays, strings, dictionaries, and dynamic objects are independently owned. Borrowed parser views expire on the next read; see [buffering](../buffering-and-benchmarks/). All materializers can throw during enumeration when conversion fails. Use `foreach` or dispose enumerators explicitly on early exit.

For typed objects use [object mapping](../mapper-object-builder/); for asynchronous consumption use [async reading](../async-reading/); for columnar analytics use [Arrow batches](../apache-arrow/).

[Reader filters](../reader-filtering/) apply before output rows are materialized,
including objects, arrays, dictionaries, dynamic records, and tables. Default CSV
constructor projection can reuse values already parsed by filters; a custom span
mapper controls its own parsing.
