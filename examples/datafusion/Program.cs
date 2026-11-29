using Apache.DataFusion;
using PocketCsvDataFusion;

if (args.Length < 6)
    return Usage();

using var context = new SessionContext();
var tableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
for (var start = 1; start < args.Length;)
{
    if (args[start] != "--table" || start + 4 >= args.Length)
        return Usage();

    var end = Array.IndexOf(args, "--table", start + 4);
    if (end == -1)
        end = args.Length;

    var name = args[start + 1];
    var columns = args[start + 2].Split(',').Select(column => column.Split(':')).ToArray();
    var lineEnding = args[start + 3];
    if (string.IsNullOrWhiteSpace(name) || !tableNames.Add(name) || end == start + 4
        || lineEnding is not ("lf" or "crlf")
        || columns.Any(column => column.Length != 2 || string.IsNullOrWhiteSpace(column[0])
            || column[1] is not ("string" or "int64" or "decimal"))
        || columns.Select(column => column[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
    {
        return Usage();
    }

    var provider = new CsvStreamingTableProvider(columns, lineEnding, args[(start + 4)..end]);
    context.RegisterStreamingTable(name, provider);
    start = end;
}

using var result = context.Sql(await File.ReadAllTextAsync(args[0]));
result.Show(20);
return 0;

static int Usage()
{
    Console.Error.WriteLine("Usage: PocketCsvDataFusion <query.sql> --table <name> <column:type,...> <lf|crlf> <input.csv> [input.csv ...] [--table ...]");
    Console.Error.WriteLine("Use unique table and column names and one of these types: string, int64, decimal.");
    return 2;
}
