namespace PocketCsvReader;

/// <summary>Base for readers that can be built with a source.</summary>
public abstract class ReaderWithSource
{
    private ReaderSource? _source;

    protected internal ReaderSource BoundSource => _source
        ?? throw new InvalidOperationException("Supply an input or build the reader with a source.");

    internal void SetSource(ReaderSource source) => _source = source;
}
