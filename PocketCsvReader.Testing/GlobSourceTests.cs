using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class GlobSourceTests
{
    [Test]
    public void MatchesRootRelativeFilePathsInOrdinalOrder()
    {
        using var root = new TestInputDirectory();
        root.Write("month=02/b.csv", "2");
        root.Write("month=01/a.csv", "1");
        root.Write("month=02/nested/c.csv", "3");
        root.Write("month=02/extra.csv", "4");
        root.Write("top.csv", "5");
        root.Write("upper.CSV", "6");
        Directory.CreateDirectory(Path.Combine(root.Path, "month=01", "z.csv"));

        Assert.That(ReadGlob(root, @"month=*\?.csv"), Is.EqualTo(new[] { "1", "2" }));
        Assert.That(ReadGlob(root, "**/*.csv"), Is.EqualTo(new[] { "1", "2", "4", "3", "5" }));
        Assert.That(ReadGlob(root, "month=*/**/**/c.csv"), Is.EqualTo(new[] { "3" }));
        Assert.That(ReadGlob(root, "top.csv/**"), Is.EqualTo(new[] { "5" }));
        Assert.That(ReadGlob(root, "*.txt"), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OpensFilesOnDemandAndClosesEachBeforeAdvancing(bool preview)
    {
        using var root = new TestInputDirectory();
        var first = root.Write("a.csv", "1");
        var second = root.Write("b.csv", "2");
        using var firstLock = Lock(first);
        using var secondLock = Lock(second);

        var factories = From.Glob(root.Path, "*.csv").ToArray();
        Assert.That(factories, Has.Length.EqualTo(2));

        firstLock.Dispose();
        var csv = new CsvReaderBuilder().WithDialect(dialect => dialect.WithHeader(false)).Build();
        using (var rows = csv.ToDataReader(factories))
        {
            Assert.Throws<IOException>(() => Lock(first));
            Assert.That(rows.Read(), Is.True);
            Assert.That(rows.GetString(0), Is.EqualTo("1"));
            if (!preview)
            {
                secondLock.Dispose();
                Assert.That(rows.Read(), Is.True);
                Assert.That(rows.GetString(0), Is.EqualTo("2"));
                using var firstReopened = Lock(first);
                Assert.Throws<IOException>(() => Lock(second));
            }
        }

        secondLock.Dispose();
        using var firstClosed = Lock(first);
        using var secondClosed = Lock(second);
    }

    [TestCase("/absolute/*.csv")]
    [TestCase("../*.csv")]
    [TestCase("C:\\data\\*.csv")]
    [TestCase("a//*.csv")]
    public void RequiresRootRelativePatterns(string pattern)
        => Assert.Throws<ArgumentException>(() => From.Glob(".", pattern));

    private static FileStream Lock(string path) => File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static List<string> ReadGlob(TestInputDirectory root, string pattern)
    {
        var csv = new CsvReaderBuilder().WithDialect(dialect => dialect.WithHeader(false)).Build();
        using var rows = csv.ToDataReader(From.Glob(root.Path, pattern));
        var result = new List<string>();
        while (rows.Read())
            result.Add(rows.GetString(0));
        return result;
    }
}
