using System.IO.Compression;

namespace PocketCsvReader.Extractors;

/// <summary>Exposes one exact, ordinal ZIP entry path from a seekable source.</summary>
public sealed class ZipEntryExtractor : IExtractor
{
    private readonly string _entryPath;
    private readonly long _maxPayloadSize;

    public ZipEntryExtractor(string entryPath, long maxPayloadSize = 1L << 30)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPath);
        ArgumentOutOfRangeException.ThrowIfNegative(maxPayloadSize);
        (_entryPath, _maxPayloadSize) = (entryPath, maxPayloadSize);
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source, seekable: true);
        // ZIP directories contain offsets measured from the archive origin.
        return Compression.ZipDecompressor.OpenEntry(source, SelectEntry);
    }

    private ZipArchiveEntry SelectEntry(ZipArchive archive)
    {
        ZipArchiveEntry? selected = null;
        foreach (var entry in archive.Entries)
        {
            if (!string.Equals(entry.FullName, _entryPath, StringComparison.Ordinal)) continue;
            if (selected is not null)
                throw new InvalidDataException($"ZIP entry '{_entryPath}' is ambiguous.");
            selected = entry;
        }
        if (selected is null || selected.Name.Length == 0)
            throw new InvalidDataException($"ZIP file entry '{_entryPath}' was not found.");
        if (selected.Length > _maxPayloadSize)
            throw new InvalidDataException($"ZIP entry '{_entryPath}' exceeds the configured payload size.");
        return selected;
    }
}
