using System.Data;
using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class CsvRowProcessingTest
{
    [TestCase(1, CsvInputMode.Utf8Bytes, 128)]
    [TestCase(4, CsvInputMode.Utf8Bytes, 128)]
    [TestCase(4, CsvInputMode.Utf8Bytes, 1024)]
    [TestCase(4, CsvInputMode.DecodedChars, 128)]
    public async Task MapsMultilineRecordsInSourceOrderAcrossBatchBoundaries(int workers, CsvInputMode inputMode, int bufferSize)
    {
        const int rowCount = 3000;
        var source = new StringBuilder("Id,Text\n");
        for (int i = 0; i < rowCount; i++)
            source.Append($"{i},\"row \"\"{i}\"\"\ncontinued\"\n");

        var reader = new CsvReaderBuilder()
            .WithDialect(x => x.WithHeader(true).WithLineTerminator("\n"))
            .WithStreamInitialization(new(InputMode: inputMode))
            .WithParserOptimizations(new(BufferSize: bufferSize, ReadAhead: false))
            .WithParallelRowProcessing(workers)
            .Build();
        using var syncInput = new MemoryStream(Encoding.UTF8.GetBytes(source.ToString()));
        using var asyncInput = new MemoryStream(syncInput.ToArray());
        var expected = Enumerable.Range(0, rowCount).Select(i => (i, $"row \"{i}\"\ncontinued")).ToArray();

        Assert.That(reader.MapRows(syncInput, ReadRow).ToArray(), Is.EqualTo(expected));
        var actual = new List<(int, string)>();
        await foreach (var row in reader.MapRowsAsync(asyncInput, ReadRow))
            actual.Add(row);
        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(syncInput.CanRead && asyncInput.CanRead, Is.True);

        static (int, string) ReadRow(IDataRecord row) => (row.GetInt32(0), row.GetString(1));
    }

    [Test]
    public void StartsConcurrentWorkersAndPreservesCallbackOrderInTheOutput()
    {
        var reader = CreateReader(2);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(
            "Id\n" + string.Join('\n', Enumerable.Range(0, 130)) + "\n"));
        using var started = new CountdownEvent(2);
        var actual = reader.MapRows(input, row =>
        {
            var id = row.GetInt32(0);
            if (id is 0 or 64)
            {
                started.Signal();
                if (!started.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Two batches did not start concurrently.");
            }
            return id;
        }).ToArray();

        Assert.That(actual, Is.EqualTo(Enumerable.Range(0, 130)));
    }

    [Test]
    public void DeliversRowsBeforeTheFirstMappingError()
    {
        var reader = CreateReader(2);
        using var input = new MemoryStream("Id\n0\n1\n2\n"u8.ToArray());
        using var rows = reader.MapRows(input, row => row.GetInt32(0) == 1
            ? throw new FormatException("Failed mapping") : row.GetInt32(0)).GetEnumerator();

        Assert.That(rows.MoveNext(), Is.True);
        Assert.That(rows.Current, Is.Zero);
        Assert.That(() => rows.MoveNext(), Throws.TypeOf<FormatException>().With.Message.EqualTo("Failed mapping"));
        Assert.That(input.CanRead, Is.True);
    }

    [Test]
    public void DeliversIndexedRowsBeforeAnOverwideRecord()
    {
        const int validRows = 500;
        var source = new StringBuilder("Id\n");
        for (int i = 0; i < validRows; i++)
            source.Append(i).Append('\n');
        source.Append("500,extra\n501\n");

        var reader = CreateReader(4);
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(source.ToString()));
        using var rows = reader.MapRows(input, row => row.GetInt32(0)).GetEnumerator();

        for (int i = 0; i < validRows; i++)
        {
            Assert.That(rows.MoveNext(), Is.True);
            Assert.That(rows.Current, Is.EqualTo(i));
        }

        Assert.That(() => rows.MoveNext(), Throws.TypeOf<InvalidDataException>()
            .With.Message.EqualTo("The record 502 contains 1 more field than expected."));
    }

    [Test]
    public async Task CancelsBufferedEnumerationWithoutClosingCallerStream()
    {
        var reader = CreateReader(2);
        using var input = new MemoryStream("Id\n0\n1\n2\n"u8.ToArray());
        using var stop = new CancellationTokenSource();
        await using var rows = reader.MapRowsAsync(input, r => r.GetInt32(0), stop.Token).GetAsyncEnumerator();
        Assert.That(await rows.MoveNextAsync(), Is.True);
        stop.Cancel();

        Assert.That(async () => await rows.MoveNextAsync(), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(input.CanRead, Is.True);
    }

    [Test]
    public void UsesTheParallelSettingForExistingObjectMapping()
    {
        var reader = CreateReader(2);
        using var input = new MemoryStream("Id\n4\n5\n6\n"u8.ToArray());

        Assert.That(reader.To<Item>(input).Select(item => item.Id), Is.EqualTo(new[] { 4, 5, 6 }));
        Assert.That(input.CanRead, Is.True);
    }

    private static CsvReader CreateReader(int workers) => new CsvReaderBuilder()
        .WithDialect(x => x.WithHeader(true).WithLineTerminator("\n"))
        .WithStreamInitialization(StreamInitializationOptions.Utf8)
        .WithParallelRowProcessing(workers)
        .Build();

    private sealed record Item(int Id);
}
