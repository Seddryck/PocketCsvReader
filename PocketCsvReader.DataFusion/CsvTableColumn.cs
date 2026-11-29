namespace PocketCsvReader.DataFusion;

/// <summary>Maps a CSV header to its SQL column type.</summary>
public sealed record CsvTableColumn(string Name, CsvTableColumnType Type);
