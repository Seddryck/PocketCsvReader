---
title: EXIF metadata
tags: [quick-start, exif, media]
---

See [Input sources](../input-sources/) for supported inputs, source binding, and ownership.

`PocketCsvReader.Media` streams one typed data record per image. It supports .NET 8, 9, and 10. For JPEG input, install the media reader and the package containing the JPEG segment extractor.

```sh
dotnet add package PocketCsvReader.Media
dotnet add package PocketCsvReader.Extractors
```

## Select tags and read a folder

Configure an extractor explicitly with `WithExtractor`. For JPEG, choose the APP1 segment whose payload starts with `Exif\0\0` and strip that identifier. The media reader passes the resulting TIFF stream to its EXIF parser. Additional extractors run in declaration order, so an archive extractor can open a JPEG before the JPEG extractor selects its metadata.

Both tag selection options below produce the same two typed columns. Set `useNamedTags` to `false` to use directory identifiers and numeric tag IDs. You can also mix both forms in one builder.

```csharp
using System;
using PocketCsvReader;
using PocketCsvReader.Extractors;
using PocketCsvReader.Media;
using PocketCsvReader.Media.Configuration;

var builder = new ExifReaderBuilder()
    .WithExtractor(new JpegSegmentExtractor(0xE1, "Exif\0\0"u8, stripIdentifier: true));
var useNamedTags = true;

if (useNamedTags)
{
    builder.WithTag<string>(ExifTag.Model, "Camera")
        .WithTag<DateTime>(ExifTag.DateTimeOriginal, "CapturedAt");
}
else
{
    builder.WithTag<string>("IFD0", 0x0110, "Camera")
        .WithTag<DateTime>("Exif SubIFD", 0x9003, "CapturedAt");
}

var exif = builder.Build();
using var rows = exif.ToDbDataReader(From.Glob("./photos", "**/*.jpg"));

while (rows.Read())
{
    Console.WriteLine($"{rows["Camera"]} | {rows["CapturedAt"]}");
}
```

`ToDataReader` returns the underlying `IAsyncDataReader`. Both reader methods accept lazy image paths or stream factories. `From.Glob` matches paths case-sensitively and returns them in ordinal order. Each read opens the next image and closes it before returning the row. Consume the current record before advancing. Missing selected tags produce `DBNull.Value`. Use `WithTag<object>` to retrieve a parser value in its original type. If the selected payload is absent or invalid, the extraction or parsing error reaches the caller.

`ReadAsync` checks cancellation before opening an image and disposes the image stream asynchronously. Extracting and decoding the metadata uses synchronous reads. The JPEG extractor reads through the selected metadata segment, and the media reader does not decode pixels or create a data table.

## Discover parser directories and tag IDs

Use the same configured reader to list the tag identifiers for a sample image. `ReadTags` leaves the supplied stream open.

```csharp
using var image = File.OpenRead("sample.jpg");
foreach (var entry in exif.ReadTags(image))
{
    var tag = entry.Tag;
    Console.WriteLine($"{tag.Directory} #{tag.DirectoryOccurrence} 0x{tag.Id:X} {entry.Name}");
}
```

Use the reported directory and numeric ID with `WithTag<T>(directory, tagId, columnName)`. Directory names are case-sensitive. `IFD0` is an alias for `Exif IFD0`. When the parser reports multiple directories with the same name, pass the reported one-based `directoryOccurrence` as the fourth argument. Numeric selection also works with vendor directories and tags the parser exposes without a named shortcut.
