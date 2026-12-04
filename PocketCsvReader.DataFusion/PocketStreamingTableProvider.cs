using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.DataFusion;

namespace PocketCsvReader.DataFusion;

/// <summary>Adapts independently readable PocketCsvReader Arrow streams to DataFusion tables.</summary>
public abstract class PocketStreamingTableProvider : StreamingTableProvider
{
    private const string SourceSchema = "pocket_csv_sources";

    /// <summary>Registers this provider as a SQL table in the supplied session.</summary>
    public void Register(SessionContext context, string tableName)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        if (!SupportsPushdown)
        {
            context.RegisterStreamingTable(tableName, this);
            return;
        }

        var table = QuoteIdentifier(tableName);
        var scanColumn = QuoteIdentifier(CountScanColumn);
        context.RegisterStreamingTable(SourceSchema, tableName, this);
        // Arrow .NET 23 cannot export an empty schema over the C Stream interface.
        // Keep one column in the scan when SQL projects only a row count.
        using var view = context.Sql($"""
            CREATE VIEW {table} AS
            SELECT * FROM {SourceSchema}.{table}
            WHERE COALESCE(LENGTH(CAST({scanColumn} AS VARCHAR)), 0) >= 0
            """);
    }

    public sealed override IArrowArrayStream Scan() => Scan(StreamingTableScanRequest.Empty);

    public sealed override IArrowArrayStream Scan(StreamingTableScanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!SupportsPushdown)
            return OpenScan(StreamingTableScanRequest.Empty, Schema);

        var outputSchema = request.HasProjection
            ? new Schema(request.Projection.Select(Schema.GetFieldByName), Schema.Metadata)
            : Schema;
        return OpenScan(request, outputSchema);
    }

    /// <summary>Names a column castable to SQL VARCHAR for the count-only scan workaround.</summary>
    /// <value>The name of a column to keep in count-only scans.</value>
    protected virtual string CountScanColumn => Schema.FieldsList[0].Name;

    /// <summary>Opens a fresh stream with the given output schema for each scan.</summary>
    /// <remarks>
    /// Sources that enable pushdown must apply the supplied filters, projection, and limit.
    /// The consumer owns the returned stream and its batches.
    /// </remarks>
    protected abstract IArrowArrayStream OpenScan(StreamingTableScanRequest request, Schema outputSchema);

    private static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
