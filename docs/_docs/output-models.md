---
title: Choose an output model
tags: [usage]
---

Choose an output based on the row shape and lifetime your application needs. See [Input sources](../input-sources/) for files, streams, decoded text, and builder-bound sources.

## Compare outputs

| API | Contents | Streaming | Who disposes the row reader |
| --- | --- | --- | --- |
| `ToDataReader`, `ToDataReaderAsync` where available | Current row, typed/raw getters | Yes | The caller disposes the returned reader. |
| `ToDbDataReader`, `ToDbDataReaderAsync` | Standard ADO.NET row reader | Yes, with format-specific async behavior | The caller disposes the returned reader. |
| `To<T>` | Constructor-mapped or custom-mapped objects | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToAsync<T>` | Async mapped objects | Yes | The async enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToArrayString`, `ToArrayStringAsync` | `string?[]` in current field order | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToObjectArrays`, `ToObjectArraysAsync` | `object?[]`, parsed values | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToDictionaries`, `ToDictionariesAsync` | Read-only string-keyed parsed values | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToDynamic`, `ToDynamicAsync` | `ExpandoObject` with parsed members | Yes | The enumerator disposes it when enumeration ends or the enumerator is disposed. |
| `ToDataTable` | Complete in-memory table | No | The method disposes it before returning the table. |

The output determines when the row reader is disposed. Input ownership follows the overload or source. With `ReaderSource`, the same rules apply to every output above and to Arrow outputs. The reader owns files and factory-created streams. A caller-supplied stream or text reader stays open by default. Use `leaveOpen: false` to transfer ownership when the reader acquires it. Disposing an ADO.NET adapter also disposes its underlying row reader. See [stream lifetimes](../stream-lifetimes/) for legacy overload defaults and [migrate before 3.0](../input-sources/#migrate-legacy-overloads-before-30) for equivalent `ReaderSource` calls.

`ToDataTable` loads the complete input synchronously. Its default text mode keeps ordinary columns as strings and generated CSV row numbers as integers. Pass `DataTableColumnTypes.Schema` to keep parsed CLR values and store nulls as `DBNull.Value`. CSV keeps undeclared columns as strings and preserves the header on empty input. Other readers use the field types they expose. On empty input, schema mode creates columns when the reader still exposes a layout after its first read.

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

## Output matrix

Each row sequence supports synchronous and asynchronous enumeration. `To<T>` and `ToAsync<T>` use a constructor or callback. `MapRows` and `MapRowsAsync` expose the live row to the callback. Arrays, dictionaries, and dynamic results own their row values. Shape methods normalize `DBNull.Value` to `null`. String shapes keep source text for flat files and use invariant formatting for typed provider values, including base64 for binary data.

| Reader family | Forward-only rows | Typed mapping | Shaped arrays, dictionaries, dynamic | DataTable | Arrow stream | Arrow batches |
| --- | --- | --- | --- | --- | --- | --- |
| CSV | PocketCsvReader and ADO.NET | Sync and async, including span mapping | Sync and async | Text or schema | Sync and async | Sync and async, with optional source info |
| Fixed-width | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| JSON / JSONC | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| JSON tables | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| NDJSON | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| Markdown tables | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| Logfmt / LTSV | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| Common / Combined / W3C web logs | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| CEF / LEEF | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| EXIF metadata | PocketCsvReader and ADO.NET | Sync and async | Sync and async | Text or schema | Sync and async | Sync and async |
| Avro | ADO.NET, scalar columns | Sync and async | Sync and async | Text or schema | Native, sync and async | Native, sync and async |
| Parquet | ADO.NET, scalar leaves | Sync and async | Sync and async | Text or schema | Native, sync and async | Native, sync and async |
| Arrow integration JSON | ADO.NET, supported scalars | Sync and async | Sync and async | Text or schema | Native, sync and async, with a lazy variant | Native, sync and async |
| ClickHouse columnar JSON | ADO.NET, supported scalars | Sync and async | Sync and async | Text or schema | Native, sync and async, with a lazy variant | Native, sync and async |
| NetCDF CDL | ADO.NET, supported scalar projection | Sync and async | Sync and async | Text or schema | Native, sync and async | Native, sync and async |

Row outputs use the core APIs. Converting a flat reader or EXIF rows to Arrow requires the optional Arrow package. For native Arrow formats, use the format reader's own Arrow methods to retain metadata, nested columns, precision, and native batch behavior. Calling the generic Arrow extensions through `IRowReader` converts the row projection to Arrow using the shared scalar column types.

### Asynchronous opening and reading

- Flat-file readers acquire input on the first read. `ReadAsync` uses async source discovery, async factories, and async buffered I/O. Parsing buffered data runs on the calling thread.
- Avro, Parquet, Arrow integration JSON, ClickHouse columnar JSON, and NetCDF CDL expose `ToDataReaderAsync` for async opening and `ReadAsync` for async advancement. Shared async shapes and mapping select that opening path. When you open a binary or Arrow-native reader synchronously, later advancement retains the transport mode selected at opening. Parquet and Avro call their native decoders on workers when asynchronous input is requested.
- EXIF asynchronously discovers and opens input, then invokes its extractor and metadata decoder synchronously. Its async APIs support cancellation between images. The metadata decoder requires a stream that supports synchronous reads.
- Native columnar readers keep their existing buffering and staging model. The row adapter advances through one Arrow batch at a time. ClickHouse may stage packed columns before yielding its first batch, and CDL stages input before producing its configured row projection.

Pass a cancellation token to the async API or use `WithCancellation` when enumerating. Dispose an async enumerator on early exit. A reader opened explicitly stays the caller's responsibility.

### Scalar projection and layout

- Avro supports top-level scalar columns, including dictionary-backed enums. Parquet supports scalar leaves under non-repeated structs using their dotted paths. Select supported columns with `ToDataReader` or `ToDataReaderAsync` when a file also contains unsupported columns. Both readers keep their existing scalar type mappings.
- Arrow integration JSON, ClickHouse and CDL expose scalar CLR values. The row adapter rejects nested and repeated columns, nanosecond timestamp and time columns, Decimal128 precision above 28, and Decimal256 with `NotSupportedException`. A duration must fit in whole CLR ticks. Binary row values are copied so they can outlive the batch. Use the native Arrow outputs for other Arrow types.
- Tables and Arrow streams take a single input. Flat-file and EXIF row sequences can advance through multiple inputs. Avro, Parquet, Arrow integration JSON, ClickHouse and CDL use one input for row outputs and accept multiple inputs through native Arrow batch enumerables. Those batches retain each input's schema.
- Arrays, dictionaries, and dynamic rows reflect the current record's layout. Shared tables require a stable column count and name per ordinal. Schema tables also require stable field types. A flat-file table or row-to-Arrow conversion reports a layout change with `InvalidDataException`. CSV's existing concrete table overloads retain their CSV field-width rules. Use a configured stable projection when labels or W3C directives can change.

### Schema and metadata inspection

| Capability | API |
| --- | --- |
| Declared row layout | `ReadSchema` for fixed-width, Common Log Format, W3C, Avro, and Parquet |
| Sampled schema or dialect | `CsvInference`, `NdjsonInference`, and `KeyValueInference` for Logfmt / LTSV |
| Native Arrow schema and metadata | `Schema` on the format's `IArrowArrayStream` |
| EXIF tags | `ExifReader.ReadTags` for directory names and tag IDs |

See [Shared schema discovery](../shared-schema/) for declared and inferred layouts.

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
    Console.WriteLine($"{row["Id"]?.GetType().Name}: {row["Name"]}");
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
