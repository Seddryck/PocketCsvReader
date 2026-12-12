using Apache.Arrow;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Arrow.Testing;

public sealed class RowReaderContractTests
{
    [Test]
    public async Task BoundInterfaceUsesAsyncRowsAndProducesTypedArrowBatches()
    {
        var source = ReaderSource.From(_ => ValueTask.FromResult<Stream>(new MemoryStream("Id\n7\n8\n"u8.ToArray())));
        IRowReader reader = Builder().From(source).Build();
        var values = new List<int?>();
        await foreach (var batch in reader.ToArrowBatchesAsync(new ArrowOptions { BatchSize = 1 }))
        {
            using (batch)
                values.Add(((Int32Array)batch.Column(0)).GetValue(0));
        }
        Assert.That(values, Is.EqualTo(new[] { 7, 8 }));
    }

    [Test]
    public void SharedArrowRejectsAColumnLayoutChange()
    {
        var source = ReaderSource.From(new[] { ReaderSource.Text("First\n7\n"), ReaderSource.Text("Second\n8\n") });
        IRowReader reader = Builder().Build();
        Assert.Throws<InvalidDataException>(() => reader.ToArrowBatches(source).ToArray());
    }

    [Test]
    public void SynchronousBatchesRejectAnAsyncOnlyMemberBeforeOpeningIt()
    {
        bool opened = false;
        var source = ReaderSource.From(new[]
        {
            ReaderSource.Text("Id\n7\n"),
            ReaderSource.From(_ =>
            {
                opened = true;
                return ValueTask.FromResult(Stream.Null);
            })
        });
        IRowReader reader = Builder().Build();
        var error = Assert.Throws<ReaderSourceNotSupportedException>(() => reader.ToArrowBatches(source).First());
        Assert.That(error!.Reason, Is.EqualTo(ReaderSourceRejection.RequiresAsync));
        Assert.That(opened, Is.False);
    }

    private static CsvReaderBuilder Builder()
        => new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithLineTerminator("\n"))
            .WithSchema(schema => schema.Indexed().WithField<int>());
}
