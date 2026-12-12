using Apache.Arrow;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Arrow.Testing;

public class ReaderSourceTests
{
    [Test]
    public async Task BoundCsvSourceProducesArrowBatchesWithASharedHeader()
    {
        var source = ReaderSource.From(new[]
        {
            ReaderSource.Text("Id\n7\n"),
            ReaderSource.Text("8\n")
        });
        var reader = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithoutHeaderRepeat().WithLineTerminator("\n"))
            .WithSchema(schema => schema.Indexed().WithField<int>())
            .From(source).Build();

        var values = new List<int?>();
        await foreach (var result in reader.ToArrowBatchesAsync())
        {
            using var batch = result.Batch;
            var column = (Int32Array)batch.Column(0);
            for (int index = 0; index < column.Length; index++)
                values.Add(column.GetValue(index));
        }
        Assert.That(values, Is.EqualTo(new[] { 7, 8 }));
    }
}
