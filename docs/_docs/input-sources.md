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
| Deferred stream | `ReaderSource.From(open)` for a synchronous or cancellation-aware asynchronous factory |
| Multiple inputs | `ReaderSource.From(streams)`, `ReaderSource.From(openers)`, or `ReaderSource.From(sources)` |
| Files matched in a directory | `ReaderSource.From(From.Glob(root, pattern))` |
| ZIP, TAR, or TAR.GZ entries matched by a glob | `ReaderSource.From(From.Archive(path, pattern))` |
| Files with partition metadata | `ReaderSource.From(partitionedFiles)` |
| S3 or ADLS Gen2 directory | `ObjectStorageSource.Directory(...)` from `PocketCsvReader.ObjectStorage` |

```csharp
var file = ReaderSource.File("events.ndjson");
var text = ReaderSource.Text("{\"id\":1}\n");
using var input = File.OpenRead("events.ndjson");
var stream = ReaderSource.From(input, leaveOpen: true);
var glob = ReaderSource.From(From.Glob("./incoming", "**/*.ndjson"));
var archive = ReaderSource.From(From.Archive("events.tar.gz", "**/*.ndjson"));
```

An asynchronous opener can use a caller-owned client. The reader passes the active read's cancellation token to the opener.

```csharp
using var http = new HttpClient();
var source = ReaderSource.From(async token =>
    await http.GetStreamAsync("https://example.com/events.ndjson", token));

await using var rows = new NdjsonReaderBuilder().Build().ToDataReader(source);
while (await rows.ReadAsync())
    Console.WriteLine(rows["id"]);
```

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
