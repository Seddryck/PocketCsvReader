namespace PocketCsvReader.DataFusion;

/// <summary>Configures the files, schema, partitions, and optional bitmap keys for a CSV table.</summary>
public sealed class CsvStreamingTableOptions
{
    public required IReadOnlyList<CsvTableColumn> Columns { get; init; }

    public IReadOnlyList<string> Filenames { get; init; } = [];

    public string LineTerminator { get; init; } = "\r\n";

    public string? HiveRoot { get; init; }

    public IReadOnlyList<string> PartitionColumns { get; init; } = [];

    public IReadOnlyList<string> BitmapIndexColumns { get; init; } = [];
}
