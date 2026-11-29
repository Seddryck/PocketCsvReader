using Apache.DataFusion;
using PocketCsvReader.DataFusion;

if (args.Length < 6)
    return Usage();

var buildIndexes = args[0] == "--build-indexes";
using var context = buildIndexes ? null : new SessionContext();
var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
for (var start = 1; start < args.Length;)
{
    if (args[start] is not ("--table" or "--hive-table") || start + 4 >= args.Length)
        return Usage();

    var hive = args[start] == "--hive-table";
    var end = Array.FindIndex(args, start + 4, value => value is "--table" or "--hive-table");
    if (end == -1)
        end = args.Length;
    var bitmapStart = Array.FindIndex(args, start + 4, end - start - 4, value => value == "--bitmap");
    if (bitmapStart >= 0 && bitmapStart != end - 2)
        return Usage();
    var inputEnd = bitmapStart >= 0 ? bitmapStart : end;

    var name = args[start + 1];
    var columns = args[start + 2].Split(',').Select(column => column.Split(':')).ToArray();
    var lineEnding = args[start + 3];
    if (string.IsNullOrWhiteSpace(name) || !tableNames.Add(name) || inputEnd == start + 4
        || (hive && inputEnd != start + 6) || (buildIndexes && bitmapStart < 0)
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

    var indexColumns = bitmapStart >= 0 ? args[bitmapStart + 1].Split(',') : [];
    if (indexColumns.Distinct(StringComparer.Ordinal).Count() != indexColumns.Length
        || indexColumns.Any(key => !columns.Any(column => column[0] == key && column[1] is "string" or "int64")))
        return Usage();

    var provider = new CsvStreamingTableProvider(new CsvStreamingTableOptions
    {
        Columns = columns.Select(column => new CsvTableColumn(column[0], column[1] switch
        {
            "string" => CsvTableColumnType.String,
            "int64" => CsvTableColumnType.Int64,
            _ => CsvTableColumnType.Decimal,
        })).ToArray(),
        LineTerminator = lineEnding == "lf" ? "\n" : "\r\n",
        Filenames = hive ? [] : args[(start + 4)..inputEnd],
        HiveRoot = hive ? args[start + 4] : null,
        PartitionColumns = partitionColumns,
        BitmapIndexColumns = indexColumns,
    });
    start = end;
    if (context is null)
    {
        provider.BuildIndexes();
        continue;
    }
    provider.Register(context, name);
}

if (context is null)
    return 0;

using var result = context.Sql(await File.ReadAllTextAsync(args[0]));
result.Show(20);
return 0;

static int Usage()
{
    Console.Error.WriteLine("Usage: PocketCsvDataFusion <query.sql|--build-indexes> <table groups...>");
    Console.Error.WriteLine("  --table <name> <column:type,...> <lf|crlf> <input.csv> [input.csv ...]");
    Console.Error.WriteLine("  --hive-table <name> <column:type,...> <lf|crlf> <root> <partition-column,...>");
    Console.Error.WriteLine("  Append --bitmap <column,...> to a table group to select string or int64 index keys.");
    Console.Error.WriteLine("Use unique table and column names and one of these types: string, int64, decimal.");
    return 2;
}
