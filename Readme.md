# PocketCsvReader

PocketCsvReader reads CSV and other structured text through forward-only data readers and streaming row outputs. Optional packages support CSVY, JSON/JSONC, NDJSON, fixed-width, Markdown tables, LTSV, logfmt, web logs, and security logs. The projects target .NET 8, 9, and 10.

[Documentation](https://seddryck.github.io/PocketCsvReader/docs/why-pocketcsvreader/) · [Installation](https://seddryck.github.io/PocketCsvReader/docs/installation/) · [Contributing](contributing.md)

## Packages

| Package | Purpose |
| --- | --- |
| `PocketCsvReader` | CSV/TSV and shared APIs |
| `PocketCsvReader.Frictionless` | Native Frictionless Data Package v2 table configuration |
| `PocketCsvReader.Csvy` | Streaming CSVY with YAML metadata |
| `PocketCsvReader.Json` | JSON and JSONC with projection and stable field layout for object records |
| `PocketCsvReader.Ndjson` | NDJSON with projection and stable field layout for object records |
| `PocketCsvReader.Indexing` | [Indexed lookups](https://seddryck.github.io/PocketCsvReader/docs/indexing/) with sparse, Bloom, zone map, hash, bitmap, and inverted indexes, plus an opt-in scan fallback |
| `PocketCsvReader.ObjectStorage` | [Async Hive-style partition discovery and reads](https://seddryck.github.io/PocketCsvReader/docs/file-partitions/#discover-partitions-in-object-storage) for CSV and other supported flat-file formats on Amazon S3 and Azure Data Lake Storage Gen2 |
| `PocketCsvReader.FixedWidth` | [Fixed-width text](https://seddryck.github.io/PocketCsvReader/docs/fixed-width/) with fields at fixed character positions |
| `PocketCsvReader.Extractors` | [Composable binary payload extraction](https://seddryck.github.io/PocketCsvReader/docs/stream-extractors/) |
| `PocketCsvReader.Media` | [Streaming EXIF metadata](https://seddryck.github.io/PocketCsvReader/docs/exif-metadata/) |
| `PocketCsvReader.Markdown` | [GitHub Flavored Markdown pipe tables](https://seddryck.github.io/PocketCsvReader/docs/markdown-tables/) |
| `PocketCsvReader.KeyValue` | [LTSV and logfmt](https://seddryck.github.io/PocketCsvReader/docs/key-value-formats/) with column projection, aliases, and stable field layout |
| `PocketCsvReader.WebLogs` | [Common, Combined, and W3C web logs](https://seddryck.github.io/PocketCsvReader/docs/web-log-formats/) |
| `PocketCsvReader.SecurityLogs` | [CEF and LEEF security logs](https://seddryck.github.io/PocketCsvReader/docs/security-log-formats/) |
| `PocketCsvReader.Arrow` | Apache Arrow output |
| `PocketCsvReader.Arrow.ColumnarJson` | [Columnar JSON](https://seddryck.github.io/PocketCsvReader/docs/columnar-json/) (ClickHouse exports and Arrow fixtures) |
| `PocketCsvReader.Arrow.NetCdf` | [Textual NetCDF CDL](https://seddryck.github.io/PocketCsvReader/docs/netcdf-cdl/) |
| `PocketCsvReader.Avro` | [Avro Object Container Files](https://github.com/Seddryck/PocketCsvReader/tree/main/PocketCsvReader.Avro) (Windows x64) |
| `PocketCsvReader.Chrononuensis` | Temporal period parsers |
| `PocketCsvReader.NetTopologySuite` | WKT and GeoJSON geometry parsers |

## First example

```sh
dotnet add package PocketCsvReader
```

```csharp
using System.Text;
using PocketCsvReader.Configuration;

var csv = new CsvReaderBuilder()
    .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
    .Build();
using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Id,Name\n1,Ada\n"));
using var reader = csv.ToDataReader(stream);
while (reader.Read())
    Console.WriteLine($"{reader.GetInt32(0)}: {reader.GetString(1)}");
// 1: Ada
```

See [output models](https://seddryck.github.io/PocketCsvReader/docs/output-models/), [reader filtering](https://seddryck.github.io/PocketCsvReader/docs/reader-filtering/), [object mapping](https://seddryck.github.io/PocketCsvReader/docs/mapper-object-builder/), [async reading](https://seddryck.github.io/PocketCsvReader/docs/async-reading/), [inference](https://seddryck.github.io/PocketCsvReader/docs/schema-inference/), and [performance guidance](https://seddryck.github.io/PocketCsvReader/docs/parser-optimizations/) for complete behavior and limitations.

Shared ownership, null, conversion, and performance contracts have their authoritative home in the documentation rather than duplicated README sections.

## CSVY and Frictionless metadata

Install `PocketCsvReader.Csvy` to open a CSV file with Frictionless YAML front matter. The reader exposes the native Data Package v2 resource metadata and streams data through the CSV reader.

Use a configured reader for lazy object mapping. Each input supplies its own dialect and schema from YAML, and asynchronous enumeration reads both the metadata and the payload asynchronously.

```csharp
var csvy = new CsvyReader(ReaderSource.File("measurements.csvy"));
var ids = csvy.To(row => row.GetFieldValue<int>("id"));

await foreach (var id in csvy.ToAsync(row => row.GetFieldValue<int>("id"), cancellationToken))
    Console.WriteLine(id);
```

Use `To<T>` or `ToAsync<T>` with an omitted mapper to map the columns to a constructor in order. Pass an explicit `ReaderSource` for a file, stream, or sequence of inputs. Supplied streams can specify ownership through `ReaderSource.From(stream, leaveOpen: true)`.

To inspect metadata from a single input before reading its rows, use `CsvyReader.Open` or `await CsvyReader.OpenAsync`, and dispose the returned reader after using it. The opened reader exposes `Metadata`, `DataReader`, and the bound `To<T>` and `ToAsync<T>` methods over that cursor.

```csharp
using PocketCsvReader.Csvy;

using var csvy = CsvyReader.Open("measurements.csvy");
Console.WriteLine(csvy.Metadata.Name);
var reader = csvy.DataReader;
while (reader.Read())
    Console.WriteLine(reader.GetValue(0));
```

Files use UTF-8 by default, with byte-order-mark detection. Pass an explicit `Encoding` to read another encoding. Stream inputs can be non-seekable; use `leaveOpen: true` to retain ownership of a supplied stream. If the front matter omits the dialect, the reader uses the opening marker's line ending and default CSV dialect settings.

For standalone resource metadata independent of CSVY framing, install `PocketCsvReader.Frictionless` and construct a CSV profile directly.

```csharp
using Packata.DataPackage;
using Packata.DataPackage.Serialization;
using PocketCsvReader;
using PocketCsvReader.Frictionless;

using var descriptor = File.OpenRead("resource.yaml");
var resource = new DataPackageFactory().LoadResourceFromStream(descriptor, SerializationFormat.Yaml);
var reader = new CsvReader(FrictionlessProfile.Create(resource));
```

The adapter maps field types, numeric and temporal formats, missing-value tokens and delimited dialect properties. Structured fields (including array, object and geometry values) are exposed as text. It uses field names or ordinals according to the schema's matching mode. Data validation constraints remain available in the native metadata. Missing-value sequences follow PocketCsvReader's existing unquoted-token semantics. Multi-character delimiters and non-bare numeric formats are unsupported.
