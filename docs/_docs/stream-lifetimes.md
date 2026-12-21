---
title: Stream ownership and reader lifetimes
tags: [usage]
---

See [Input sources](../input-sources/) for supported inputs, source binding, and ownership.

Opening, buffering, enumeration, and disposal are different events. Keep supplied input alive until the owning reader or enumerator finishes, and dispose it on early exit. Filename overloads stream input too.

## Ownership with ReaderSource

The source determines who owns the input. This rule applies whether you open a row reader, enumerate mapped rows or Arrow batches, or materialize a table. Files and factory-created streams belong to the reader. A caller-supplied stream or text reader stays open by default. Use `leaveOpen: false` to transfer ownership when the reader acquires it.

The output determines who disposes the row reader and when. Dispose a returned row reader or Arrow stream yourself. Row and batch enumerators dispose their reader when enumeration ends or the enumerator is disposed. `ToDataTable` disposes its reader during the call.

## Legacy overload defaults

These examples describe 2.x overloads that take paths, streams, or factory sequences directly. PocketCsvReader 3.0 will remove the superseded overloads. Use the [migration guide](../input-sources/#migrate-legacy-overloads-before-30) to preserve ownership when switching to `ReaderSource`.

| API/path | Creation and reading | Supplied stream after completion/disposal |
| --- | --- | --- |
| `ToDataReader` / `ToDbDataReader` | Filename opens when called; rows read on advancement | Closed by reader/adapter |
| CSV `To<T>` | Lazy object enumeration | Left open; caller owns it |
| CSV `ToAsync<T>` | Lazy async enumeration | Left open; caller owns it |
| Shared arrays/dictionaries/dynamic outputs | Reader created during enumeration | Closed when enumeration completes, fails, or is disposed |
| Extension-reader `To<T>` | Data-reader mapper; constructor-based filename mapping may open when called | Closed by its enumerator |
| `ToCommonLog` / `ToCombinedLog` | Typed extension-reader enumeration | Closed by its enumerator |
| `ToDataTable` | Entire table read during the call | Closed during the call |
| CSV batch data reader | First input opened during construction | Inputs closed as batch advances/disposes |
| CSV batch with asynchronous factories | First input opened on the first asynchronous read | Returned streams closed on advancement, failure, cancellation during a read, or disposal |
| Arrow batches | Reader owned by batch enumeration | Follows the underlying data-reader overload |

Explicit reader constructors that expose `leaveOpen` allow a different ownership choice. Check the actual overload; a general claim that all stream overloads leave input open is incorrect. An enumerator that is abandoned without disposal cannot reliably release its reader.

## Non-seekable input and cancellation

Readers with forward-only framing support non-seekable streams. Encoding policy and inference have separate requirements: see [initialization](../fluent-api-resource/) and [inference](../schema-inference/#streams). Buffering can consume beyond the returned row, so `Stream.Position` is not a reliable current-record location. Use [source positions](../source-positions/).

`ReadAsync` forwards cancellation to supported input operations. Do not resume consumption after interruption during I/O unless the API explicitly guarantees recovery. Open a fresh reader over replayable input to restart. Cancellation does not undo bytes already read or callback side effects.

## Record memory versus output values

Internal record spans, memory views, and reused field metadata expire on the next read or disposal. Parse/copy values synchronously when a custom mapper receives them. Returned strings and ordinary materialized row outputs remain valid afterwards. A custom mapper that returns borrowed storage must establish its own ownership; the library cannot make that output independent automatically.

Keep any [Arrow RecordBatch](../apache-arrow/) alive until its consumer finishes, then dispose it separately. Reader disposal does not replace consumer disposal of a retained batch.

## Batch local files by glob

```csharp
using var rows = csv.ToDataReader(From.Glob(
    root: "data/readings",
    pattern: "month=*/*.csv"));

while (rows.Read())
    Console.WriteLine(rows["sensor_id"]);
```

Patterns match complete, case-sensitive paths relative to the root. Use `/` or `\` between segments. Within a segment, `*` matches zero or more characters and `?` matches one character. A whole `**` segment matches zero or more path segments, so `**/*.csv` includes CSV files directly in the root. Directory links under the root are skipped.

Enumerating `From.Glob` discovers names and yields file factories in ordinal order by root-relative path. No matches produce an empty batch. By default, constructing the batch opens the first file. Each subsequent file opens after the previous file closes. Disposing an early preview closes the active file and leaves later files unopened.

## Batch entries in a ZIP or TAR archive

```csharp
using var rows = csv.ToDataReader(From.Archive(
    archive: "sensor-timeseries.tar.gz",
    pattern: "data/readings/month=*/*.csv"));

while (rows.Read())
    Console.WriteLine(rows["sensor_id"]);
```

`From.Archive` recognizes `.zip`, `.tar`, and `.tar.gz` by extension. The glob follows the same rules as `From.Glob` and matches regular files by their archive-root-relative names. Matches follow ZIP directory order or TAR header order. No matches produce an empty batch.

ZIP opens each selected entry on demand. TAR and gzip-compressed TAR traverse entries in a single pass. Pass the archive sequence directly to the CSV batch reader, which consumes that sequence in order even when configured for parallel files. The batch closes the archive when reading completes, fails, or the batch is disposed.

When enumerating the factories yourself, invoke each factory once while it is current. Finish reading and dispose its stream before advancing. Dispose the enumerator when you stop early.
