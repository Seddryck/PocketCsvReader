namespace PocketCsvReader;

/// <summary>Identifies the current input and its optional file-level partition metadata.</summary>
public sealed record ReaderSourceInfo(string? Path, object? Partition);

/// <summary>Reports the input from which the current record was read.</summary>
public interface IReaderSourceInfo
{
    ReaderSourceInfo? CurrentInput { get; }
}
