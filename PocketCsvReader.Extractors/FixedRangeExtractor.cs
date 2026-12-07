namespace PocketCsvReader.Extractors;

/// <summary>Exposes a fixed byte range from the current origin of a seekable or forward-only source.</summary>
public sealed class FixedRangeExtractor : IExtractor
{
    private readonly long _offset;
    private readonly long _length;

    public FixedRangeExtractor(long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length > long.MaxValue - offset)
            throw new ArgumentOutOfRangeException(nameof(length), "The range exceeds the supported offset.");
        (_offset, _length) = (offset, length);
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        ExtractionInput.Skip(source, _offset);
        return new PayloadStream(source, _length);
    }
}
