---
title: Stream extractors
tags: [quick-start, binary, streams]
---

Install the optional `PocketCsvReader.Extractors` package for .NET 8, 9, or 10. The extractor implementations use standard .NET APIs and the `IExtractor` contract from `PocketCsvReader`.

```sh
dotnet add package PocketCsvReader.Extractors
```

An extractor accepts a readable binary stream at its current position and opens one payload. The reader you select interprets the payload's encoding, fields, and schema. Extraction also works on its own when you need the original payload bytes.

<!-- example: zip-csv-extraction -->
```csharp
using System;
using System.IO;
using System.IO.Compression;
using PocketCsvReader.Configuration;
using PocketCsvReader.Extractors;

using var source = new MemoryStream();
using (var zip = new ZipArchive(source, ZipArchiveMode.Create, leaveOpen: true))
{
    using var data = zip.CreateEntry("customers.csv").Open();
    data.Write("Id,Name\n1,Ada\n"u8);
}
source.Position = 0;

var reader = new CsvReaderBuilder()
    .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
    .WithExtractor(new ZipEntryExtractor("customers.csv"))
    .Build();

using var rows = reader.ToDataReader(source);
while (rows.Read())
    Console.WriteLine(rows["Name"]);
```

<!-- output: zip-csv-extraction -->
```text
Ada
```

## Compose stages across files

Each call to `WithExtractor` adds a stage. Stages run in order when the reader starts reading each selected source. Partition filtering still selects the original sources. Configure repeated headers if every payload has its own CSV header.

```csharp
using PocketCsvReader.Configuration;
using PocketCsvReader.Extractors;

var query = new CsvReaderBuilder()
    .WithDialect(d => d.WithHeader().WithHeaderRepeat())
    .FromFiles(Directory.EnumerateFiles("./archives", "*.tar"))
    .WithExtractor(new TarEntryExtractor("data.zip"))
    .WithExtractor(new ZipEntryExtractor("customers.csv"))
    .Build();

using var rows = query.ToDataReader();
while (rows.Read())
    Console.WriteLine(rows["Name"]);
```

The shared binary-stream reader builders support extraction for CSV, JSON, JSON tables, NDJSON, fixed-width, Markdown, key/value, web logs, and security logs. It also works with their existing output adapters and with CSV stream factories. `TextReader` supplies decoded characters and cannot be used with an extraction-configured reader. Indexes and parallel file partitions based on original byte offsets cannot be used on extracted payloads. An optional index can fall back to scanning the extracted rows. Position tracking, when available, describes the payload.

## Compression order

Use `WithContainerCompression("gzip")` for a compressed outer source such as `archive.tar.gz`. Use `WithResource(r => r.WithCompression("gzip"))` if the final extracted payload is compressed, for example when a TAR entry holds `customers.csv.gz`. Initialization applies outer decompression, then extractors in declaration order, then payload decompression and encoding detection.

Compression settings are explicit when using an extraction pipeline. A filename or member name ending in `.zip` or `.gz` does not add another decompression stage. Use `ZipEntryExtractor` for ZIP selection. ZIP decompression through the resource settings uses the first entry and requires seekable input in an extraction pipeline. A forward-only stage such as gzip decompression cannot feed a seek-only extractor unless the caller supplies a seekable intermediate stream.

## Standalone payloads

```csharp
using PocketCsvReader.Extractors;

using var source = File.OpenRead("model.safetensors");
using var header = new LengthPrefixedExtractor(
    prefixSize: 8, littleEndian: true, maxPayloadSize: 16 * 1024 * 1024).Extract(source);
// Read the JSON header from header. The tensor bytes follow the payload.
```

```csharp
using PocketCsvReader.Extractors;

using var jpeg = File.OpenRead("image.jpg");
using var exif = new JpegSegmentExtractor(0xE1, "Exif\0\0"u8, stripIdentifier: true).Extract(jpeg);
// exif starts with the raw TIFF header.
```

Dispose the payload before its source. Payloads may share the source's cursor, so use one active consumer per source. Reuse extractor instances with independent sources, including in parallel. In a reader pipeline, disposal unwinds the wrappers in reverse order and follows the reader API's existing input ownership rules. The extraction contract is synchronous. Async reader APIs use asynchronous payload reads where the underlying streams support them.

## Extractors and limits

Container offsets are measured from the source's current position. Occurrences are one-based. Seekable inputs can validate an advertised range up front. On forward-only inputs, a truncated payload can first surface when it is read.

| Extractor | Selection and input requirements |
| --- | --- |
| `ZipEntryExtractor` | Exact case-sensitive archive path on a seekable input. Duplicate matches fail. The uncompressed size limit defaults to 1 GiB and is configurable. Uses the ZIP central directory. |
| `TarEntryExtractor` | Exact case-sensitive regular-file path with a configurable payload size limit. Seekable TARs are checked for duplicates. Forward-only TARs return the first match. Nested ZIP requires a seekable TAR entry. Handles the regular entries supported by .NET's TAR reader. |
| `FixedRangeExtractor` | Nonnegative offset and byte count. Seeks when possible and skips incrementally otherwise. |
| `LengthPrefixedExtractor` | Unsigned 1-, 2-, 4- or 8-byte length in either byte order, optional prefix offset and configurable maximum size. Works with forward-only input. |
| `FooterExtractor` | Fixed length and optional distance from the logical source end. Requires seekable input. |
| `DelimitedSectionExtractor` | First opening marker and the next closing marker, with independent inclusion flags. The scan limit defaults to 1 MiB. Forward-only input buffers the selected section within that limit. |
| `JpegSegmentExtractor` | Marker byte, optional identifier prefix and occurrence. Can remove the identifier. Stops at the first start-of-scan marker. Works with forward-only input. |
| `PngChunkExtractor` | Chunk type and occurrence. Returns raw chunk data. Skips framing and CRCs during navigation without verifying checksums. Works with forward-only input. |
| `RiffChunkExtractor` | Top-level FourCC and occurrence inside a little-endian RIFF form. Honors word padding. Works with forward-only input. RF64 and RIFX are unsupported. |
| `IsoBmffBoxExtractor` | Type or slash-delimited path such as `moov/udta`, with an occurrence. Supports extended sizes and size-to-end boxes when the parent boundary is known. Supports forward-only input with explicitly sized top-level boxes. Path components must contain child boxes immediately in their payload. |

Extracted metadata stays in its original format. Use a separate parser for XML, EXIF/TIFF, or other payload formats. PNG compressed text remains compressed and ISO BMFF extraction does not reconstruct HEIF items. Set size and scan limits to match expected inputs. No extractor writes an archive member to disk.
