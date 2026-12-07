namespace PocketCsvReader;

/// <summary>Exposes one binary payload from a readable input stream.</summary>
/// <remarks>
/// The source's current position is the origin. The returned stream starts at the beginning
/// of the payload and may be forward-only. Disposing it releases extraction resources
/// and leaves the source open. Instances may be reused concurrently with independent sources.
/// </remarks>
public interface IExtractor
{
    Stream Extract(Stream source);
}
