using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using PocketCsvReader.Arrow;
using PocketCsvReader.Configuration;

if (args.Length < 4 || args[2] is not ("lf" or "crlf"))
{
    Console.Error.WriteLine("Usage: CsvToArrow <output.arrow> <column:type,...> <lf|crlf> <input.csv> [input.csv ...]");
    return 2;
}

var columns = args[1].Split(',').Select(column => column.Split(':')).ToArray();
if (columns.Any(column => column.Length != 2 || string.IsNullOrWhiteSpace(column[0])
        || column[1] is not ("string" or "int64" or "decimal"))
    || columns.Select(column => column[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
{
    Console.Error.WriteLine("Use unique column names and one of these types: string, int64, decimal.");
    return 2;
}

var columnNames = columns.Select(column => column[0]).ToArray();
var csv = new CsvReaderBuilder()
    .WithDialect(dialect => dialect.WithDelimiter(',').WithHeader()
        .WithLineTerminator(args[2] == "lf" ? "\n" : "\r\n"))
    .WithSchema(schema =>
    {
        var named = schema.Named();
        foreach (var column in columns)
        {
            switch (column[1])
            {
                case "string":
                    named.WithField<string>(column[0]);
                    break;
                case "int64":
                    named.WithField<long>(column[0]);
                    break;
                default:
                    named.WithNumberField<decimal>(column[0]);
                    break;
            }
        }

        return named;
    })
    .WithProjection(columnNames)
    .Build();

var output = new FileStream(args[0], FileMode.CreateNew);
try
{
    await using (output)
    {
        ArrowFileWriter? writer = null;
        ArrowTypeId[] outputTypes = [];
        try
        {
            foreach (var filename in args[3..])
            {
                await using var input = File.OpenRead(filename);
                if (input.Length == 0)
                    continue;

                using var arrow = await csv.ToArrowStreamAsync(input);
                var fields = arrow.Schema.FieldsList;
                if (!fields.Select(field => field.Name).SequenceEqual(columnNames))
                    throw new InvalidDataException($"The parsed columns in '{filename}' do not match the requested schema.");

                if (writer is null)
                {
                    outputTypes = fields.Select(field => field.DataType.TypeId).ToArray();
                    writer = new ArrowFileWriter(output, arrow.Schema);
                    await writer.WriteStartAsync();
                }
                else if (!fields.Select(field => field.DataType.TypeId).SequenceEqual(outputTypes))
                {
                    throw new InvalidDataException($"The parsed column types in '{filename}' do not match the output schema.");
                }

                while (await arrow.ReadNextRecordBatchAsync() is { } batch)
                {
                    using (batch)
                        await writer.WriteRecordBatchAsync(batch);
                }
            }

            if (writer is null)
                throw new InvalidDataException("At least one input file must have a CSV header.");

            await writer.WriteEndAsync();
        }
        finally
        {
            writer?.Dispose();
        }
    }
}
catch
{
    File.Delete(args[0]);
    throw;
}

return 0;
