using Apache.Arrow;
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

var fields = new List<Field>();
var csv = new CsvReaderBuilder()
    .WithDialect(dialect => dialect.WithDelimiter(',').WithHeader()
        .WithLineTerminator(args[2] == "lf" ? "\n" : "\r\n"))
    .WithSchema(schema =>
    {
        var named = schema.Named();
        foreach (var column in columns)
        {
            var name = column[0];
            IArrowType type;
            switch (column[1])
            {
                case "string":
                    named.WithField<string>(name);
                    type = StringType.Default;
                    break;
                case "int64":
                    named.WithField<long>(name);
                    type = Int64Type.Default;
                    break;
                default:
                    named.WithNumberField<decimal>(name);
                    type = new Decimal128Type(38, 18);
                    break;
            }

            fields.Add(new Field(name, type, nullable: true));
        }

        return named;
    })
    .WithProjection(columns.Select(column => column[0]).ToArray())
    .Build();

var output = new FileStream(args[0], FileMode.CreateNew);
try
{
    using (output)
    using (var writer = new ArrowFileWriter(output, new Schema(fields, null)))
    {
        writer.WriteStart();
        foreach (var batch in csv.ToArrowBatches(args[3..]))
        {
            using (batch)
            {
                var parsedFields = batch.Batch.Schema.FieldsList;
                if (parsedFields.Count != fields.Count || !parsedFields.Zip(fields).All(pair =>
                    pair.First.Name == pair.Second.Name && pair.First.DataType.TypeId == pair.Second.DataType.TypeId))
                {
                    throw new InvalidDataException("The parsed columns do not match the requested Arrow schema.");
                }

                writer.WriteRecordBatch(batch.Batch);
            }
        }

        writer.WriteEnd();
    }
}
catch
{
    File.Delete(args[0]);
    throw;
}

return 0;
