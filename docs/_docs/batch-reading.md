---
title: Read multiple files and number rows
tags: [usage]
---

See [Input sources](../input-sources/) for supported inputs, source binding, and ownership.

CSV can expose several inputs as one forward-only `CsvBatchDataReader`. Supply filenames, already-open streams, or functions that open streams. Stream factories avoid opening every file up front.

## Example with stream factories

<!-- example: batch-reader -->
```csharp
using System.Text;
using PocketCsvReader.Configuration;

var csv = new CsvReaderBuilder()
    .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
    .WithRowNumber()
    .Build();
Func<Stream>[] inputs =
[
    () => new MemoryStream(Encoding.UTF8.GetBytes("Name\nAda\n")),
    () => new MemoryStream(Encoding.UTF8.GetBytes("Name\nGrace\n"))
];
using var reader = csv.ToDataReader(inputs);
while (reader.Read())
    Console.WriteLine($"{reader.GetInt32(0)}: {reader.GetString(1)}");
```

<!-- output: batch-reader -->
```text
1: Ada
2: Grace
```

For files, call `csv.ToDataReader(new[] { "part1.csv", "part2.csv" })`. `ToDbDataReader` has corresponding batch overloads. These overloads call synchronous factories even when rows are read with `ReadAsync(token)`.

## Parallel file reads

Use `WithParallelFiles` on the builder to opt in to file-level parallelism. The batch still exposes one cursor through the existing `ToDataReader` and `ToDbDataReader` overloads.

```csharp
var csv = new CsvReaderBuilder()
    .WithDialect(d => d.WithHeader())
    .WithParallelFiles(4, preserveInputOrder: false)
    .Build();

using var reader = csv.ToDataReader(new[] { "part-1.csv", "part-2.csv" });
while (await reader.ReadAsync(cancellationToken))
{
    var source = reader.CurrentSource!.Value;
    Console.WriteLine($"{source.FileName}:{source.RecordNumber} {reader.GetString(0)}");
}
```

The default is one reader with sequential delivery. `WithParallelFiles(4)` processes up to four files at once and returns them in input order. Passing `preserveInputOrder: false` lets batches from different files interleave as they become ready. Rows within each input remain in source order. Workers resolve the first input's schema and any inherited header before reading subsequent inputs.

`CurrentSource` reports a zero-based input index, the filename when supplied, a one-based record number within that input, and the existing `RecordPosition` when tracking is enabled. `DbDataReaderAdapter` exposes the same property. Generated row numbers, reader filters, and skip/take follow delivery order, so their results can vary across unordered runs.

Parallel reads start on the first advance. For filenames and synchronous factories, that advance selects synchronous or asynchronous I/O for the workers. Each worker buffers a bounded number of records. The first batch from each input is published after at most 64 records. Later batches can carry more records under the same storage limit, which reduces worker-to-consumer handoffs. Batch storage is reused after the consumer advances past it. Disposing or cancelling an active batch returns buffered storage, stops the workers, and closes owned streams. Keep asynchronous factories cancellation-aware and make any callbacks used by multiple parsers, such as a bad-data handler, thread-safe. Worker errors include the source and can surface after rows have been delivered.

With a column projection, workers still parse the complete CSV row for quoting and field-count checks. They hand off the selected field data when the profile has no filters, computed columns, or array fields. Those profiles keep full rows available to the consumer.

## Process rows from one file concurrently

Use the single-file row processing option when converting records into objects or other values is a significant part of the workload. The reader scans the input in order and distributes bounded batches of complete records to workers. Results arrive in source order, including records with quoted line breaks.

The existing file-level option is also available under its original name, `WithBatchParallelism`.


Use `WithParallelRowProcessing` with `To<T>`, `ToAsync<T>`, `MapRows`, or `MapRowsAsync`. The ordinary `ToDataReader` cursor stays sequential within each input. Row filters and position tracking use sequential mapping. A span mapper or MapRows callback can run concurrently with callbacks for other records. The typed data-reader delegate passed directly to To runs sequentially. Return values you own, and access the current record only during the callback.


```csharp
var csv = new CsvReaderBuilder()
    .WithParallelRowProcessing(4)
    .Build();

using var stream = File.OpenRead("events.csv");
foreach (var entry in csv.MapRows(stream, row => (Id: row.GetInt32(0), Text: row.GetString(1))))
    Console.WriteLine(entry);
```


## Read byte ranges of one CSV file concurrently

Use `MapPartitionedRows` or `MapPartitionedRowsAsync` for one local, uncompressed UTF-8 CSV file. The reader finds record boundaries outside quoted fields, gives each byte range an independent reader, and returns mapped values in file order. The first reader supplies the header and schema to the others. The default is up to four readers.

```csharp
var csv = new CsvReaderBuilder().Build();
foreach (var entry in csv.MapPartitionedRows("events.csv", row => (Id: row.GetInt32(0), Text: row.GetString(1))))
    Console.WriteLine(entry);
```

For an unquoted dialect with a single header record or no header, the reader probes around each nominal byte split concurrently and finds the next record terminator. Long records can reduce the number of usable splits. For quoted input and multiple header rows, boundary discovery reads through the final split before yielding rows. The callback and any custom parsers it invokes must be thread-safe. Each callback receives only the current record and should return an owned value.

These methods use a sequential reader for other encodings, compression, row filters, skip/take windows, row numbering, position tracking, and dialects requiring features such as comments or explicit escape characters. Forward-only streams use the existing stream mapping APIs.


## Asynchronous stream factories

Pass an `IEnumerable<Func<CancellationToken, ValueTask<Stream>>>` to `ToDataReader`, `ToDbDataReader`, or `CsvBatchDataReader.FromAsyncStreamFactories` when opening an input requires asynchronous I/O. The first `ReadAsync` opens the first input. With sequential reading, later factories are awaited in order as needed, after the previous input has been disposed. An empty factory sequence returns no rows.

```csharp
using System.Net.Http;
using PocketCsvReader.Configuration;

static async Task PrintRemoteCsvAsync(HttpClient http, IEnumerable<Uri> uris, CancellationToken token)
{
    var csv = new CsvReaderBuilder()
        .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
        .Build();
    var openers = uris.Select(uri =>
        (Func<CancellationToken, ValueTask<Stream>>)(async ct => await http.GetStreamAsync(uri, ct)));

    await using var reader = csv.ToDataReader(openers);
    while (await reader.ReadAsync(token))
        Console.WriteLine(reader.GetString(0));
}
```

The caller owns the `HttpClient` and keeps it alive until the batch is disposed. `GetStreamAsync` provides the response body stream directly and the batch takes ownership of that stream. [Microsoft Learn](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.getstreamasync?view=net-10.0)

Factories receive the active read token and should pass it to their I/O. Return a readable stream positioned at the start of the CSV. A factory owns any resources it allocates until it returns the stream. If a factory uses `SendAsync` directly, it must dispose the response on failure and arrange for disposing the returned stream to release the response on success.

A read that starts with a cancelled token leaves the batch available for another read. Cancellation or failure during acquisition or record reading closes the batch and disposes its active stream. Dispose the reader after the active read finishes. Use `await using` to allow asynchronous stream cleanup. Unused factories are never invoked during disposal.

Synchronous `Read()` throws `NotSupportedException`. The database adapter's `HasRows` also throws until the first completed `ReadAsync` determines whether the batch contains rows. After that it returns the cached value.

## Headers and schema

By default, each file has its own header (`HeaderRepeat = true`). Use `WithHeaderRepeat(false)` when only the first file supplies a header; the batch carries those names forward. All inputs use the same profile. Keep column order, conversion schema, and header expectations compatible across files.

## Ownership

Sequential filename, stream, and synchronous-factory batches open their first input during construction. Advancing closes the previous stream. Disposing closes the current stream and releases the batch enumerator. The batch owns provided streams and streams returned by factories. Prefer factories for many files and dispose a batch even if no records are read. Do not reuse a consumed stream sequence without resetting/reopening it.

Use [partitioned CSV queries](../file-partitions/) to discover metadata and defer opening the first file until a row request.

## Generated row numbers

`WithRowNumber()` prepends an `int` column named `rowNumber`; `WithRowNumber("recordId")` chooses its name, and `WithoutRowNumber()` disables it. The last call wins. Null, empty, or whitespace names are rejected. A name exactly colliding with a source column throws `InvalidDataException`.

Numbers start at one for each reader and continue across batch inputs. Headers, comments, and records skipped by malformed-data recovery do not consume a generated row number. [Reader filters](../reader-filtering/) run after numbering, so filtered-out data records consume a number and leave gaps. Multiline CSV records receive one number. Overflow beyond `Int32` throws.

Constructor mapping requires an additional first parameter for the generated value; custom CSV span mappers receive its field first. Tables and parsed row outputs expose an integer; string arrays expose a decimal string. Source schema indexes remain indexes of the original columns. Generated row numbers differ from [source positions](../source-positions/), which identify source records and offsets and can count skipped malformed records differently.
