namespace PocketCsvReader.Configuration;

/// <summary>Builds a configured reader together with its input without opening the input.</summary>
public sealed class SourceBoundReaderBuilder<TReader>
    where TReader : ReaderWithSource
{
    private readonly Func<TReader> _build;
    private readonly ReaderSource _source;

    internal SourceBoundReaderBuilder(Func<TReader> build, ReaderSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        (_build, _source) = (build, source);
    }

    public TReader Build()
    {
        var reader = _build();
        reader.SetSource(_source);
        return reader;
    }
}
