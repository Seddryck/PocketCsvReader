namespace PocketCsvReader.Arrow;

/// <summary>Controls batch sizing and conversion for CSV and flat-file Arrow readers.</summary>
public sealed class ArrowOptions
{
    /// <summary>Gets the default options used when no options are supplied.</summary>
    /// <value>The shared default options.</value>
    public static ArrowOptions Default { get; } = new();

    /// <summary>Gets the maximum number of rows in a returned batch. Defaults to 65,536.</summary>
    /// <value>A positive number of rows.</value>
    public int BatchSize { get; init; } = 65_536;

    /// <summary>Gets whether eligible parallel CSV reads convert rows on the CSV workers.</summary>
    /// <remarks>
    /// Defaults to true. The CSV reader configuration controls parallelism and input ordering.
    /// Worker conversion requires a typed schema with a stable projection or a shared header and a full first row.
    /// <see cref="PocketCsvReader.Configuration.CsvReaderBuilder.WithoutBuildBatchesOnWorkers"/>
    /// disables worker conversion for the reader, even when this option is true.
    /// Delivery-order operations such as row numbers and global skip/take use consumer conversion.
    /// </remarks>
    /// <value>True to enable worker conversion for supported configurations.</value>
    public bool BuildBatchesOnWorkers { get; init; } = true;

    internal static ArrowOptions WithBatchSize(int batchSize) => new() { BatchSize = batchSize };
}
