using Apache.DataFusion;
using PocketCsvDataFusion;

if (args.Length < 6)
    return Usage();

using var context = new SessionContext();
var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
for (var start = 1; start < args.Length;)
{
    if (args[start] is not ("--table" or "--hive-table") || start + 4 >= args.Length)
        return Usage();

    var hive = args[start] == "--hive-table";
    var end = Array.FindIndex(args, start + 4, value => value is "--table" or "--hive-table");
    if (end == -1)
        end = args.Length;

    var name = args[start + 1];
    var columns = args[start + 2].Split(',').Select(column => column.Split(':')).ToArray();
    var lineEnding = args[start + 3];
    if (string.IsNullOrWhiteSpace(name) || !tableNames.Add(name) || end == start + 4
        || (hive && end != start + 6)
        || lineEnding is not ("lf" or "crlf")
        || columns.Any(column => column.Length != 2 || string.IsNullOrWhiteSpace(column[0])
            || column[1] is not ("string" or "int64" or "decimal")))
    {
        return Usage();
    }

    var partitionColumns = hive ? args[start + 5].Split(',') : [];
    var names = columns.Select(column => column[0]).Concat(partitionColumns).ToArray();
    if (names.Any(string.IsNullOrWhiteSpace)
        || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
        return Usage();

    var provider = new CsvStreamingTableProvider(columns, lineEnding, hive ? [] : args[(start + 4)..end],
        hive ? args[start + 4] : null, partitionColumns);
    if (hive)
    {
        const string sourceSchema = "pocket_csv_sources";
        context.RegisterStreamingTable(sourceSchema, name, provider);
        var table = QuoteIdentifier(name);
        var partition = QuoteIdentifier(partitionColumns[0]);
        // Arrow .NET 23 cannot export an empty schema over the C Stream interface.
        // Keep a partition column in the scan even when SQL projects only a row count.
        using var view = context.Sql($"""
            CREATE VIEW {table} AS
            SELECT * FROM {sourceSchema}.{table}
            WHERE COALESCE(LENGTH({partition}), 0) >= 0
            """);
    }
    else
    {
        context.RegisterStreamingTable(name, provider);
    }

    start = end;
}

using var result = context.Sql(await File.ReadAllTextAsync(args[0]));
result.Show(20);
return 0;

static string QuoteIdentifier(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

static int Usage()
{
    Console.Error.WriteLine("Usage: PocketCsvDataFusion <query.sql> <table groups...>");
    Console.Error.WriteLine("  --table <name> <column:type,...> <lf|crlf> <input.csv> [input.csv ...]");
    Console.Error.WriteLine("  --hive-table <name> <column:type,...> <lf|crlf> <root> <partition-column,...>");
    Console.Error.WriteLine("Use unique table and column names and one of these types: string, int64, decimal.");
    return 2;
}
