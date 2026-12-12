namespace PocketCsvReader;

/// <summary>Identifies a capability required to use a source with a reader or output.</summary>
public enum ReaderSourceRejection
{
    RequiresByteStream,
    RequiresSeekableStream,
    RequiresAsync,
    RequiresSingleInput
}

/// <summary>Reports a source capability that a reader or output requires.</summary>
public sealed class ReaderSourceNotSupportedException : NotSupportedException
{
    internal ReaderSourceNotSupportedException(string readerName, string sourceKind, ReaderSourceRejection reason)
        : base($"{readerName} cannot read this {sourceKind} input. {Describe(reason)}")
        => (ReaderName, SourceKind, Reason) = (readerName, sourceKind, reason);

    public string ReaderName { get; }
    public string SourceKind { get; }
    public ReaderSourceRejection Reason { get; }

    private static string Describe(ReaderSourceRejection reason) => reason switch
    {
        ReaderSourceRejection.RequiresByteStream => "A byte stream is required.",
        ReaderSourceRejection.RequiresSeekableStream => "A seekable byte stream is required.",
        ReaderSourceRejection.RequiresAsync => "An asynchronous read API is required.",
        ReaderSourceRejection.RequiresSingleInput => "This output requires a single input.",
        _ => throw new ArgumentOutOfRangeException(nameof(reason))
    };
}
