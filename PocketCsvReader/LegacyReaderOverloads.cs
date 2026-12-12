namespace PocketCsvReader;

internal static class LegacyReaderOverloads
{
    internal const string File =
        "This overload will be removed in PocketCsvReader 3.0. Pass ReaderSource.File(filename) to the ReaderSource overload.";
    internal const string OwnedStream =
        "This overload will be removed in PocketCsvReader 3.0. Pass ReaderSource.From(stream, leaveOpen: false) to keep reader ownership.";
    internal const string StreamWithPolicy =
        "This overload will be removed in PocketCsvReader 3.0. Pass ReaderSource.From(stream, leaveOpen) with the same ownership policy.";
    internal const string TextReader =
        "This overload will be removed in PocketCsvReader 3.0. Pass ReaderSource.From(reader, leaveOpen) with the same ownership policy.";
    internal const string Files =
        "This overload will be removed in PocketCsvReader 3.0. Pass ReaderSource.Files(paths) to the ReaderSource overload.";
    internal const string Factories =
        "This overload will be removed in PocketCsvReader 3.0. Pass ReaderSource.From(sources) to the ReaderSource overload.";
}
