using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class ArchiveSourceTests
{
    [TestCase(".zip", false)]
    [TestCase(".tar", false)]
    [TestCase(".tar.gz", false)]
    [TestCase(".zip", true)]
    [TestCase(".tar", true)]
    [TestCase(".tar.gz", true)]
    public async Task ReadsMatchingRegularEntriesInArchiveOrder(string extension, bool useAsync)
    {
        using var root = new TestInputDirectory();
        var path = Path.Combine(root.Path, "readings" + extension);
        CreateArchive(path, extension);
        var csv = Csv();

        await using (var rows = csv.ToDataReader(From.Archive(path, "data/**/month=*/*.csv")))
        {
            var values = new List<string>();
            while (useAsync ? await rows.ReadAsync() : rows.Read())
                values.Add(rows.GetString(0));

            Assert.That(values, Is.EqualTo(new[] { "2", "1" }));
            using var closed = OpenExclusive(path);
        }

        using var empty = csv.ToDataReader(From.Archive(path, "other/**/*.csv"));
        Assert.That(empty.Read(), Is.False);
        using var unmatchedClosed = OpenExclusive(path);
    }

    [TestCase(".zip")]
    [TestCase(".tar")]
    [TestCase(".tar.gz")]
    public void PreviewClosesArchiveWithoutOpeningOrScanningLaterEntries(string extension)
    {
        using var root = new TestInputDirectory();
        var path = CreateBrokenArchive(root, extension);

        // A parallel-files profile must still use the archive source sequentially.
        using (var rows = Csv(workers: 2).ToDataReader(From.Archive(path, "*.csv")))
        {
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetString(0), Is.EqualTo("1"));
        }

        using (OpenExclusive(path))
        {
        }

        using var failing = Csv().ToDataReader(From.Archive(path, "*.csv"));
        Assert.That(failing.Read(), Is.True);
        if (extension == ".zip")
            Assert.Throws<InvalidDataException>(() => failing.Read());
        else
            Assert.Throws<EndOfStreamException>(() => failing.Read());
        Assert.That(failing.IsClosed, Is.True);
        using var closed = OpenExclusive(path);
    }

    [Test]
    public void OpensTheArchiveOnEnumerationAndClosesItAfterFirstFactoryFailure()
    {
        using var root = new TestInputDirectory();
        var path = Path.Combine(root.Path, "preview.zip");
        var factories = From.Archive(path, "later.csv");
        CreateBrokenArchive(root, ".zip");

        Assert.Throws<InvalidDataException>(() => Csv().ToDataReader(factories));
        using var closed = OpenExclusive(path);
    }

    [Test]
    public void ArchiveFactoriesExpireWhenUsedOrAdvanced()
    {
        using var root = new TestInputDirectory();
        var path = Path.Combine(root.Path, "readings.tar.gz");
        CreateArchive(path, ".tar.gz");
        using var factories = From.Archive(path, "**/*.csv").GetEnumerator();
        Assert.That(factories.MoveNext(), Is.True);
        var first = factories.Current;
        using (var entry = first())
        {
            Assert.That(entry.ReadByte(), Is.EqualTo((int)'2'));
            Assert.Throws<InvalidOperationException>(() => first());
        }

        Assert.That(factories.MoveNext(), Is.True);
        var unused = factories.Current;
        Assert.That(factories.MoveNext(), Is.True);
        Assert.Throws<InvalidOperationException>(() => unused());

        using var current = factories.Current();
        factories.Dispose();
        Assert.That(current.CanRead, Is.False);
        using var closed = OpenExclusive(path);
    }

    [TestCase(1)]
    [TestCase(2)]
    public void BatchEnumeratesStreamFactoriesOnlyOnce(int workers)
    {
        var enumerations = 0;
        var csv = Csv(workers);
        using var rows = csv.ToDataReader(Inputs());
        Assert.That(rows.Read(), Is.True);
        Assert.That(rows.GetString(0), Is.EqualTo("1"));
        Assert.That(rows.Read(), Is.False);
        Assert.That(enumerations, Is.EqualTo(1));

        IEnumerable<Func<Stream>> Inputs()
        {
            Assert.That(++enumerations, Is.EqualTo(1));
            yield return () => Payload("1\n");
        }
    }

    private static CsvReader Csv(int workers = 1) => new CsvReaderBuilder()
        .WithDialect(dialect => dialect.WithHeader(false).WithLineTerminator("\n"))
        .WithBatchParallelism(workers)
        .Build();

    private static void CreateArchive(string path, string extension)
    {
        (string Name, string Value)[] files =
        [
            ("./data/month=02/amount.csv", "2\n"),
            ("data/month=02/ignored.txt", "x"),
            ("data/month=01/empty.csv", ""),
            ("data/north/month=01/amount.csv", "1\n"),
            ("data/month=01/uppercase.CSV", "uppercase"),
            ("data/month=01/nested/deep.csv", "deep")
        ];

        using var output = File.Create(path);
        if (extension == ".zip")
        {
            using var zip = new ZipArchive(output, ZipArchiveMode.Create);
            foreach (var (name, value) in files)
                WriteZipEntry(zip, name, value);
            zip.CreateEntry("data/month=01/directory.csv/");
            var link = WriteZipEntry(zip, "data/month=01/link.csv", "amount.csv");
            link.ExternalAttributes = 0xA000 << 16;
            return;
        }

        using var gzip = extension == ".tar.gz" ? new GZipStream(output, CompressionMode.Compress, leaveOpen: true) : null;
        using var tar = new TarWriter((Stream?)gzip ?? output, TarEntryFormat.Ustar, leaveOpen: true);
        foreach (var (name, value) in files)
            WriteTarEntry(tar, name, value);
        tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "data/month=01/directory.csv"));
        tar.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, "data/month=01/link.csv") { LinkName = "amount.csv" });
    }

    private static string CreateBrokenArchive(TestInputDirectory root, string extension)
    {
        var path = Path.Combine(root.Path, "preview" + extension);
        using var bytes = new MemoryStream();
        if (extension == ".zip")
        {
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(zip, "first.csv", "1\n");
                WriteZipEntry(zip, "later.csv", "2\n");
            }

            // Give the second central-directory record an unsupported compression method.
            var contents = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
            var first = contents.IndexOf("PK\u0001\u0002"u8);
            var second = first + 4 + contents[(first + 4)..].IndexOf("PK\u0001\u0002"u8);
            BinaryPrimitives.WriteUInt16LittleEndian(contents[(second + 10)..], ushort.MaxValue);
        }
        else
        {
            using (var tar = new TarWriter(bytes, TarEntryFormat.Ustar, leaveOpen: true))
            {
                WriteTarEntry(tar, "first.csv", "1\n");
                WriteTarEntry(tar, "later.csv", "2\n");
            }

            // Keep the first header and its padded payload, then truncate the next header.
            bytes.SetLength(1025);
        }

        bytes.Position = 0;
        using var output = File.Create(path);
        using var gzip = extension == ".tar.gz" ? new GZipStream(output, CompressionMode.Compress, leaveOpen: true) : null;
        bytes.CopyTo((Stream?)gzip ?? output);
        return path;
    }

    private static MemoryStream Payload(string value) => new(Encoding.UTF8.GetBytes(value));

    private static FileStream OpenExclusive(string path)
        => File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static ZipArchiveEntry WriteZipEntry(ZipArchive zip, string name, string value)
    {
        var entry = zip.CreateEntry(name);
        using var stream = entry.Open();
        stream.Write(Encoding.UTF8.GetBytes(value));
        return entry;
    }

    private static void WriteTarEntry(TarWriter tar, string name, string value)
    {
        using var payload = Payload(value);
        tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, name) { DataStream = payload });
    }
}
