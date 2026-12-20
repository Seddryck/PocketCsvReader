# Read Avro files

Install the `PocketCsvReader.Avro` NuGet package in a Windows x64 application targeting .NET 8, 9, or 10. It includes the native decoder. The reader accepts Avro Object Container Files, including uncompressed, Deflate, Snappy, Zstandard, Bzip2, and XZ blocks.

```csharp
using PocketCsvReader.Avro;

var reader = new AvroReader();
await foreach (var batch in reader.ToArrowBatchesAsync("events.avro", batchSize: 8_192))
{
    using (batch)
    {
        Console.WriteLine(batch.Length);
    }
}

using var rows = reader.ToDataReader("events.avro", columns: ["id", "name"]);
while (rows.Read())
{
    var id = rows.GetInt64(0);
    var name = rows.IsDBNull(1) ? null : rows.GetString(1);
}
```

`ToArrowStream`, `ToArrowStreamAsync`, `ToArrowBatches`, and `ToArrowBatchesAsync` accept either a path or a readable stream. Streams can be non-seekable. By default the reader closes an input stream on disposal. Pass `leaveOpen: true` to retain ownership. Dispose each Arrow batch when finished with it. A batch can outlive its Arrow stream.

`ToDataReader` exposes scalar columns and returns `DBNull.Value` for nulls. Column names are case-sensitive, and the order you supply is the output order. Use the Arrow APIs to consume nested values and multi-type unions. Column selection changes the row reader's output and the decoder still reads the file's full schema.

To build from source on Windows, install Rust through rustup and the Visual Studio C++ build tools. The project builds the pinned native library with Cargo. Packing also uses PowerShell 7 to collect third-party notices.

Set `new AvroReader { UseClrLogicalTypes = true }` for CLR logical values. UUIDs become Guid, instant timestamps become UTC DateTime, and local timestamps become Unspecified DateTime. Decimal schemas in this mode must have precision 1–28 and scale from zero through precision. The default uses the original Arrow-derived row representation.

Pass a sequence of files, streams, or factories to `ReaderSource` to read containers in input order. The first header determines output metadata and field order. Set `ValidateAllContainerHeaders = true` to open and validate every header before the reader is returned. Otherwise subsequent containers are opened as needed.
