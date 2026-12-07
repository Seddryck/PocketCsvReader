namespace PocketCsvReader.Extractors;

/// <summary>Exposes a fixed byte range near the end of a seekable source.</summary>
public sealed class FooterExtractor : IExtractor
{
    private readonly long _length;
    private readonly long _distanceFromEnd;

    public FooterExtractor(long length, long distanceFromEnd = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfNegative(distanceFromEnd);
        if (length > long.MaxValue - distanceFromEnd)
            throw new ArgumentOutOfRangeException(nameof(length), "The footer exceeds the supported offset.");
        (_length, _distanceFromEnd) = (length, distanceFromEnd);
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source, seekable: true);
        ExtractionInput.RequireAvailable(source, _length + _distanceFromEnd);
        source.Position = source.Length - _length - _distanceFromEnd;
        return new PayloadStream(source, _length);
    }
}
