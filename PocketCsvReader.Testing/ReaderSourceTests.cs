using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class ReaderSourceTests
{
    [Test]
    public void BoundBuilderOpensOnReadAndDisposesTheActiveFactoryStream()
    {
        MemoryStream? opened = null;
        var source = ReaderSource.From(() => opened = Bytes("Id\n1\n"));
        var bound = Builder().From(source).Build();
        using (var rows = bound.ToDataReader())
        {
            Assert.That(opened, Is.Null);
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetString(0), Is.EqualTo("1"));
        }
        Assert.That(opened!.CanRead, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SuppliedStreamUsesTheRequestedOwnership(bool leaveOpen)
    {
        using var stream = Bytes("Id\n1\n");
        using (var rows = Builder().Build().ToDataReader(ReaderSource.From(stream, leaveOpen)))
            Assert.That(rows.Read(), Is.True);
        Assert.That(stream.CanRead, Is.EqualTo(leaveOpen));
    }

    [Test]
    public void SourceSequencePreservesCsvSharedHeadersAndPartitionMetadata()
    {
        var source = ReaderSource.From(new[]
        {
            FileSource.Partitioned("first.csv", 2024, () => Bytes("Id\n1\n")),
            FileSource.Partitioned("second.csv", 2025, () => Bytes("2\n"))
        });
        using var rows = Builder().Build().ToDataReader(source);
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows["Id"], Is.EqualTo("1"));
        Assert.That(rows.CurrentInput, Is.EqualTo(new ReaderSourceInfo("first.csv", 2024)));
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows["Id"], Is.EqualTo("2"));
        Assert.That(rows.CurrentInput, Is.EqualTo(new ReaderSourceInfo("second.csv", 2025)));
        Assert.That(rows.Read(), Is.False);
    }

    [Test]
    public void ArchiveWrapperKeepsEntriesInOrderAndDisposesOnEarlyExit()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".zip");
        try
        {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                Add("one.csv", "Id\n1\n");
                Add("two.csv", "2\n");

                void Add(string name, string contents)
                {
                    using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                    writer.Write(contents);
                }
            }

            var source = ReaderSource.From(From.Archive(path, "*.csv"));
            using (var rows = Builder().Build().ToDataReader(source))
            {
                Assert.That(rows.Read(), Is.True);
                Assert.That(rows["Id"], Is.EqualTo("1"));
            }
            using (var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.That(exclusive.CanRead, Is.True);

            using var complete = Builder().Build().ToDataReader(source);
            Assert.That(complete.Read(), Is.True);
            Assert.That(complete["Id"], Is.EqualTo("1"));
            Assert.That(complete.Read(), Is.True);
            Assert.That(complete["Id"], Is.EqualTo("2"));
            Assert.That(complete.Read(), Is.False);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task AsyncFactoryReceivesTheReadTokenAndSyncReadFailsBeforeInvokingIt()
    {
        using var cancellation = new CancellationTokenSource();
        CancellationToken? seen = null;
        var source = ReaderSource.From(token =>
        {
            seen = token;
            return ValueTask.FromResult<Stream>(Bytes("Id\n1\n"));
        });
        var reader = Builder().Build();
        using (var sync = reader.ToDataReader(source))
        {
            var error = Assert.Throws<ReaderSourceNotSupportedException>(() => sync.Read());
            Assert.That(error!.Reason, Is.EqualTo(ReaderSourceRejection.RequiresAsync));
            Assert.That(seen, Is.Null);
        }

        await using var rows = reader.ToDataReader(source);
        Assert.That(await rows.ReadAsync(cancellation.Token), Is.True);
        Assert.That(seen, Is.EqualTo(cancellation.Token));
        Assert.That(rows["Id"], Is.EqualTo("1"));
    }

    [Test]
    public async Task CanceledAcquisitionDisposesAnInputReturnedByTheFactory()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = Bytes("Id\n1\n");
        var source = ReaderSource.From(token =>
        {
            cancellation.Cancel();
            return ValueTask.FromResult<Stream>(stream);
        });
        await using var rows = Builder().Build().ToDataReader(source);
        Assert.That(async () => await rows.ReadAsync(cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(stream.CanRead, Is.False);
    }

    [Test]
    public void SingleInputOutputRejectsASequenceBeforeEnumeratingIt()
    {
        bool discovered = false;
        var source = ReaderSource.Files(Paths());
        var error = Assert.Throws<ReaderSourceNotSupportedException>(() => Builder().Build().ToDataTable(source));
        Assert.That(error!.Reason, Is.EqualTo(ReaderSourceRejection.RequiresSingleInput));
        Assert.That(discovered, Is.False);

        IEnumerable<string> Paths()
        {
            discovered = true;
            yield return "sample.csv";
        }
    }

    private static CsvReaderBuilder Builder()
        => new CsvReaderBuilder().WithDialect(dialect => dialect.WithHeader().WithoutHeaderRepeat().WithLineTerminator("\n"));

    private static MemoryStream Bytes(string contents) => new(Encoding.UTF8.GetBytes(contents));
}
