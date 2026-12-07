using System.Formats.Tar;

namespace PocketCsvReader.Extractors;

/// <summary>Exposes one regular TAR entry with the exact ordinal path.</summary>
/// <remarks>On a seekable source, duplicate regular entries fail. On a forward-only source, the first match wins.</remarks>
public sealed class TarEntryExtractor : IExtractor
{
    private readonly string _entryPath;
    private readonly long _maxPayloadSize;

    public TarEntryExtractor(string entryPath, long maxPayloadSize = long.MaxValue)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPath);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPayloadSize);
        (_entryPath, _maxPayloadSize) = (entryPath, maxPayloadSize);
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        Stream window = source.CanSeek
            ? new PayloadStream(source, source.Length - source.Position)
            : new CsvStreamSource.PrefixStream(ReadOnlyMemory<byte>.Empty, source, leaveOpen: true, fillReads: false);
        var archive = new TarReader(window);
        try
        {
            var selected = FindEntry(archive, source.CanSeek);
            if (selected.Length > _maxPayloadSize)
                throw new InvalidDataException($"TAR entry '{_entryPath}' exceeds the configured payload size.");
            return new PayloadStream(selected.DataStream ?? Stream.Null, selected.Length, owner: archive);
        }
        catch (EndOfStreamException exception)
        {
            archive.Dispose();
            throw new InvalidDataException("The TAR archive is truncated.", exception);
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private TarEntry FindEntry(TarReader archive, bool checkDuplicates)
    {
        TarEntry? selected = null;
        while (archive.GetNextEntry(copyData: false) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                || !string.Equals(entry.Name, _entryPath, StringComparison.Ordinal))
                continue;

            if (!checkDuplicates) return entry;
            if (selected is not null)
                throw new InvalidDataException($"TAR entry '{_entryPath}' is ambiguous.");
            selected = entry;
        }

        return selected ?? throw new InvalidDataException($"TAR regular file entry '{_entryPath}' was not found.");
    }
}
