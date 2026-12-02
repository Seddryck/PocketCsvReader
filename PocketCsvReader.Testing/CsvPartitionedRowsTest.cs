using System.Collections.Concurrent;
using System.Data;
using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class CsvPartitionedRowsTest
{
    [TestCase("\r\n", false)]
    [TestCase("\n", true)]
    public async Task MapsIndependentPartitionsInOrderWithSharedHeaders(string terminator, bool useAsync)
    {
        const int rows = 5000;
        var csv = new StringBuilder("Id,Value").Append(terminator);
        for (int i = 0; i < rows; i++)
        {
            csv.Append(i).Append(',');
            if (i == 40)
                csv.Append('"').Append('x', 70_000).Append(terminator).Append("\"\"end\"\"\"");
            else if (i % 41 == 0)
                csv.Append("raw\"quote");
            else
                csv.Append("\"é \"\"quoted\"\"").Append(terminator).Append("tail\"");
            if (i != rows - 1)
                csv.Append(terminator);
        }

        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, csv.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var reader = new CsvReaderBuilder()
                .WithDialect(new DialectDescriptor(LineTerminator: terminator))
                .WithStreamInitialization(StreamInitializationOptions.Utf8)
                .WithProjection("Value", "Id")
                .Build();
            var expected = reader.MapPartitionedRows(path, ReadRow, maxDegreeOfParallelism: 1).ToArray();
            Assert.That(expected, Has.Length.EqualTo(rows));
            var cursors = new ConcurrentDictionary<IDataRecord, byte>(ReferenceEqualityComparer.Instance);
            var results = new List<(int, string)>(rows);
            if (useAsync)
            {
                await foreach (var row in reader.MapPartitionedRowsAsync(path, ReadAndCount))
                    results.Add(row);
            }
            else
            {
                results.AddRange(reader.MapPartitionedRows(path, ReadAndCount));
            }

            Assert.That(results, Is.EqualTo(expected));
            Assert.That(cursors.Count, Is.EqualTo(4));

            (int, string) ReadAndCount(IDataRecord row)
            {
                cursors.TryAdd(row, 0);
                return ReadRow(row);
            }

            static (int, string) ReadRow(IDataRecord row)
                => (row.GetInt32(row.GetOrdinal("Id")), row.GetString(row.GetOrdinal("Value")));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void KeepsLiteralUtf8PreamblesAtPartitionStartsInHeaderlessFiles()
    {
        var reader = new CsvReaderBuilder().WithDialect(new DialectDescriptor(Header: false, LineTerminator: "\n")).Build();
        string path = Path.GetTempFileName();
        try
        {
            var expected = new[] { "first" }.Concat(Enumerable.Repeat("\uFEFFvalue", 4096)).ToArray();
            File.WriteAllText(path, string.Join('\n', expected));
            Assert.That(reader.MapPartitionedRows(path, row => row.GetString(0)), Is.EqualTo(expected));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void DeliversPreviousRowsBeforeThrowingAndReleasesFileOnEarlyExit()
    {
        var reader = new CsvReaderBuilder().WithDialect(new DialectDescriptor(LineTerminator: "\n")).Build();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "Id\n" + string.Join('\n', Enumerable.Range(0, 3000)));
            using (var rows = reader.MapPartitionedRows(path, row => row.GetInt32(0) == 1
                ? throw new FormatException("Mapping failed.") : row.GetInt32(0)).GetEnumerator())
            {
                Assert.That(rows.MoveNext(), Is.True);
                Assert.That(rows.Current, Is.Zero);
                Assert.That(() => rows.MoveNext(), Throws.TypeOf<FormatException>().With.Message.EqualTo("Mapping failed."));
            }

            Assert.That(reader.MapPartitionedRows(path, row => row.GetInt32(0)).Take(1).Single(), Is.Zero);
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.That(exclusive.Length, Is.GreaterThan(0));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task CancellingEnumerationReleasesTheSharedFile()
    {
        var reader = new CsvReaderBuilder().WithDialect(new DialectDescriptor(LineTerminator: "\n")).Build();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "Id\n" + string.Join('\n', Enumerable.Range(0, 3000)));
            using var stop = new CancellationTokenSource();
            await using (var rows = reader.MapPartitionedRowsAsync(path, row => row.GetInt32(0), cancellationToken: stop.Token)
                .GetAsyncEnumerator())
            {
                Assert.That(await rows.MoveNextAsync(), Is.True);
                stop.Cancel();
                Assert.That(async () => await rows.MoveNextAsync(), Throws.InstanceOf<OperationCanceledException>());
            }
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.That(exclusive.Length, Is.GreaterThan(0));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UsesSequentialReadingForNonUtf8AndPreservesRowWindows(bool window)
    {
        var builder = new CsvReaderBuilder()
            .WithDialect(new DialectDescriptor(LineTerminator: "\n"))
            .WithStreamInitialization(new(InputMode: CsvInputMode.Auto));
        if (window)
            builder.WithSkip(1).WithTake(2);
        var reader = builder.Build();
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "Id\n0\n1\n2\n3\n", Encoding.Unicode);
            var rows = new List<int>();
            await foreach (var value in reader.MapPartitionedRowsAsync(path, row => row.GetInt32(0)))
                rows.Add(value);
            Assert.That(rows, Is.EqualTo(window ? new[] { 1, 2 } : new[] { 0, 1, 2, 3 }));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
