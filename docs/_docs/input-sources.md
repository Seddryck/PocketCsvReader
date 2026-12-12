---
title: Input sources
tags: [quick-start, streams, batch, partitions]
---

A `ReaderSource` describes what to read. A reader or builder supplies the format, schema, and parsing options. The same source can be passed to any compatible reader.

## Supply a source

Pass a source to a configured reader when the input varies between calls. Bind it on a builder when you want to carry the configuration and input together.

<!-- example: reader-source-binding -->
```csharp
using PocketCsvReader;
using PocketCsvReader.Ndjson.Configuration;

var source = ReaderSource.Text("{\"id\":1}\n");

var reader = new NdjsonReaderBuilder().Build();
using var rows = reader.ToDataReader(source);
if (rows.Read())
    Console.WriteLine(rows["id"]);

// Or bind the source before building.
var bound = new NdjsonReaderBuilder().From(source).Build();
using var boundRows = bound.ToDataReader();
if (boundRows.Read())
    Console.WriteLine(boundRows["id"]);
```

<!-- output: reader-source-binding -->
```text
1
1
```

Use a [file query](../file-partitions/) when you want to filter or enumerate files by partition metadata before opening them. You can also pass existing `PartitionedFile<T>` descriptors directly to `ReaderSource.From(files)`. Row readers expose the current input's path and partition through `IReaderSourceInfo.CurrentInput` or `DbDataReaderAdapter.CurrentInput`.

## Choose an input

| Input | Factory |
| --- | --- |
| Local file or ordered paths | `ReaderSource.File(path)`, `ReaderSource.Files(paths)` |
| Literal text or an open text reader | `ReaderSource.Text(contents)`, `ReaderSource.From(textReader)` |
| In-memory bytes or an open byte stream | `ReaderSource.From(bytes)`, `ReaderSource.From(stream)` |
| HTTP or HTTPS URL | `ReaderSource.From(From.Http(uri, client))` |
| TCP or TLS stream | `ReaderSource.From(From.Tcp(host, port))` or `ReaderSource.From(From.Tls(host, port))` |
| Named pipe | `ReaderSource.From(From.NamedPipe(pipeName, serverName))` |
| Deferred stream | `ReaderSource.From(open)` for a synchronous or cancellation-aware asynchronous factory |
| Multiple inputs | `ReaderSource.From(streams)`, `ReaderSource.From(openers)`, or `ReaderSource.From(sources)` |
| Files matched in a directory | `ReaderSource.From(From.Glob(root, pattern))` |
| ZIP, TAR, or TAR.GZ entries matched by a glob | `ReaderSource.From(From.Archive(path, pattern))` |
| Files with partition metadata | `ReaderSource.From(partitionedFiles)` |
| S3 or ADLS Gen2 file | `ObjectStorageSource.File(...)` from `PocketCsvReader.ObjectStorage` |
| S3 or ADLS Gen2 directory | `ObjectStorageSource.Directory(...)` from `PocketCsvReader.ObjectStorage` |

```csharp
var file = ReaderSource.File("events.ndjson");
var text = ReaderSource.Text("{\"id\":1}\n");
using var input = File.OpenRead("events.ndjson");
var stream = ReaderSource.From(input, leaveOpen: true);
var glob = ReaderSource.From(From.Glob("./incoming", "**/*.ndjson"));
var archive = ReaderSource.From(From.Archive("events.tar.gz", "**/*.ndjson"));
```

Use `From.Http` to open a remote file on the first asynchronous read.

```csharp
using PocketCsvReader;

var uri = new Uri("https://example.com/data.csv");
var source = ReaderSource.From(From.Http(uri));

await using var rows = new CsvReader().ToDataReader(source);
while (await rows.ReadAsync())
    Console.WriteLine(rows.GetString(0));
```

The helper uses a shared HTTP client by default. Pass a caller-owned `HttpClient` to configure authentication or custom handlers. The reader forwards the read's cancellation token and disposes the response stream.

For a server that sends CSV bytes directly, use a TCP, TLS, or named-pipe source.

```csharp
var tcp = ReaderSource.From(From.Tcp("exports.example.com", 9000));
var tls = ReaderSource.From(From.Tls("exports.example.com", 8443));
var pipe = ReaderSource.From(From.NamedPipe("csv-export"));
```

These sources connect on the first asynchronous read. The reader closes the connection when it finishes or is disposed. For a finite CSV export, the server should close its sending side when it has sent all the bytes. `From.Tls` validates the server certificate against the supplied hostname. `From.NamedPipe` connects locally by default. On Windows, pass a server name as the second argument to connect remotely.

### Read a single cloud file

If you know the S3 object key or ADLS Gen2 file path, use `ObjectStorageSource.File` from `PocketCsvReader.ObjectStorage`.

```csharp
using PocketCsvReader.ObjectStorage;

var s3 = ObjectStorageSource.File(s3Client, "analytics", "exports/orders.csv");
var adls = ObjectStorageSource.File(fileSystemClient, "exports/orders.csv");
```

The ADLS Gen2 path is relative to the filesystem. Each source downloads the specified file on the first asynchronous read without listing the bucket or directory. The reader releases the download when it finishes or is disposed. The caller retains ownership of the client.

## Migrate legacy overloads before 3.0

PocketCsvReader 3.0 will remove the legacy reader overloads that take their input directly as a path, stream, text reader, or collection of inputs. Use the corresponding `ReaderSource` overload in 2.x to prepare. Where the replacement is ready, the legacy overload is marked obsolete and emits a compiler warning.

| Legacy input | Replacement |
| --- | --- |
| File name passed as a string | `ReaderSource.File(path)` |
| File names passed as an array or sequence | `ReaderSource.Files(paths)` |
| Caller-supplied stream kept open by the old overload | `ReaderSource.From(stream, leaveOpen: true)` |
| Caller-supplied stream closed by the old overload | `ReaderSource.From(stream, leaveOpen: false)` |
| Open text reader | `ReaderSource.From(textReader, leaveOpen: ...)` with the same ownership choice |
| Already-open stream sequence | `ReaderSource.From(streams, leaveOpen: ...)` with the intended ownership for all streams |
| Sync or async stream factory, or sequence of factories | `ReaderSource.From(open)` or `ReaderSource.From(openers)` |
| Glob or archive helper result | `ReaderSource.From(From.Glob(root, pattern))` or `ReaderSource.From(From.Archive(path, pattern))` |

Keep the output method and its format options where a matching overload exists. For example, pass `columns` on Avro or Parquet row readers, or keep `DataTableColumnTypes.Schema` when loading a typed CSV table. A path argument still means a file. Use `ReaderSource.Text(contents)` for literal data.

Choose stream ownership explicitly when migrating. For example, CSV's legacy `To<T>(Stream)` borrows the stream, while `ToDataTable(Stream)` owns it. `ReaderSource.From(stream)` borrows by default. To preserve automatic cleanup, specify `leaveOpen: false` and let the reader close the stream after it has acquired it. If the operation never acquires the stream, the caller still owns it. A file source or a factory opens a fresh input for each operation. An already-open stream or text reader continues from its current position.

<!-- example: migrate-legacy-reader-ownership -->
```csharp
using System.Text;
using PocketCsvReader;
using PocketCsvReader.Configuration;

var csv = new CsvReaderBuilder().WithDialect(d => d.WithoutHeader().WithLineTerminator("\n")).Build();

using var borrowed = new MemoryStream(Encoding.UTF8.GetBytes("Ada\n"));
using (var rows = csv.ToDbDataReader(ReaderSource.From(borrowed, leaveOpen: true)))
    if (rows.Read())
        Console.WriteLine(rows.GetString(0));
Console.WriteLine(borrowed.CanRead);

using var transferred = new MemoryStream(Encoding.UTF8.GetBytes("Grace\n"));
using var table = csv.ToDataTable(ReaderSource.From(transferred, leaveOpen: false));
Console.WriteLine(table.Rows[0][0]);
Console.WriteLine(transferred.CanRead);
```

<!-- output: migrate-legacy-reader-ownership -->
```text
Ada
True
Grace
False
```

Review these behavioral differences before switching an existing call:

- A source-based row reader can defer opening and reading until the first read. Keep input alive through enumeration or disposal and catch I/O or parsing errors where you consume the output. Use `ReadAsync` or an async output overload for async factories and cloud sources.
- Some source overloads return an interface or a batch reader where the older overload returned a concrete format data reader. Use standard row getters and inspect the row schema when it becomes available. Check for any use of concrete reader APIs before replacing a call.
- Source-based CSV batches currently acquire files sequentially. If you rely on parallel file or row processing, indexed byte positions, or file-backed lazy Arrow behavior, keep the applicable legacy API until its replacement is available. The [3.0 removal issue](https://github.com/Seddryck/PocketCsvReader/issues/655) tracks those compatibility checks.

## Reader and output compatibility

A **byte input** is a file, byte buffer, stream, or stream factory. **Sequences** include path lists, globs, archives, object storage directories, and composed sources. Every format below accepts a single compatible source. The sequence column lists the outputs that accept multiple inputs.

| Reader | Builder accepts `From(source)` | Decoded text | Sequence outputs |
| --- | --- | --- | --- |
| CSV | Yes | Yes | Row readers, row mappings and enumerables, Arrow batches |
| Fixed-width | Yes | Yes | Row readers, row mappings and enumerables, Arrow batches |
| JSON / JSONC, JSON tables, NDJSON | Yes | Yes | Row readers and row enumerables, Arrow batches |
| Markdown tables, Logfmt, LTSV | Yes | Yes | Row readers and row enumerables, Arrow batches |
| Common, Combined, W3C, CEF, LEEF | Yes | Yes | Row readers, row mappings and enumerables, Arrow batches |
| EXIF metadata | Yes | Requires bytes | `ToDataReader`, `ToDbDataReader` |
| Avro | Reader API | Requires bytes | Arrow batches |
| Parquet | Reader API | Requires seekable bytes | Arrow batches |
| Arrow integration JSON, ClickHouse columnar JSON, NetCDF CDL | Reader API | Yes | Arrow batches |

A `DataTable`, a schema or tag inspection that takes an input, and a single Arrow stream require a single input. Use Arrow batch enumeration to read a sequence. Each input's Arrow layout is determined separately, except CSV batch output follows the configured CSV batch header and schema rules. CSV uses ordered, sequential acquisition for `ReaderSource`; existing CSV batch overloads also offer parallel file processing.

The [output model guide](../output-models/#shared-outputs-through-irowreader) covers the common outputs available when a configured tabular reader is used through `IRowReader`.

## Opening, ownership, and errors

Creating or binding a source performs no I/O. Row readers open sources on the first read, row enumerables on enumeration, and operations that return an initialized schema when called. Inputs from factories are owned and disposed by the reader. A caller-supplied stream or text reader stays open by default. Use `leaveOpen: false` to transfer ownership when the reader acquires it. Reusing an already-open handle continues from its current position. Use a file source or a factory to get a fresh input each time. Archives are read one entry at a time.

`ReaderSourceNotSupportedException` identifies the reader, source kind, and unmet requirement through its `Reason` property.

| Reason | When it occurs |
| --- | --- |
| `RequiresByteStream` | Decoded text is supplied to a byte-only reader or to a reader configured with binary extractors. |
| `RequiresSeekableStream` | The opened stream is forward-only and the format requires seeking, as with Parquet. |
| `RequiresAsync` | A synchronous API encounters an async-only opener or discovery provider. Use `ReadAsync` or the corresponding asynchronous output API. |
| `RequiresSingleInput` | A sequence is supplied to an output that requires one input. |

Invalid arguments, I/O failures, cancellation, and malformed input retain their existing exception types.
