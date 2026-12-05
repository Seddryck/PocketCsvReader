using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

[TestFixture]
public class DirectoryLevelPartitionTest
{
    [Test]
    public void PositionalPartitionsUseLiteralNamesAndStopAtTheConfiguredDepth()
    {
        var root = Path.Combine("data", "archive");
        var year = Path.Combine(root, "2026");
        var country = Path.Combine(year, "tag=A%3DB");
        var file = Path.Combine(country, "orders.csv");
        var tree = new HivePartitionSource(root, path =>
        {
            if (path == root)
                return [year];
            if (path == year)
                return [country];
            throw new AssertionException($"Unexpected directory traversal at {path}.");
        }, path => path == country ? [file] : throw new AssertionException($"Unexpected file listing at {path}."));

        string[] keys = ["year", "country"];
        var query = new CsvDirectoryBuilder(new CsvReaderBuilder(), tree, null)
            .WithPartitions(p => p.ByDirectoryLevel(keys)).Build()
            .WithPartitionFilter(PartitionCondition.Equal("country", "tag=A%3DB"));
        keys[1] = "changed";

        var descriptor = query.EnumerateFiles().Single();
        Assert.That(descriptor.Path, Is.EqualTo(file));
        Assert.That(descriptor.Partition["year"], Is.EqualTo("2026"));
        Assert.That(descriptor.Partition["country"], Is.EqualTo("tag=A%3DB"));
    }

    [Test]
    public void PositionalPartitionKeysMustBeDistinctAndNonblank()
    {
        var directory = new CsvReaderBuilder().FromDirectory("data", "*.csv");

        Assert.Throws<ArgumentNullException>(() => directory.ByDirectoryLevel(null!));
        Assert.Throws<ArgumentException>(() => directory.ByDirectoryLevel());
        Assert.Throws<ArgumentException>(() => directory.ByDirectoryLevel("year", "year"));
        Assert.Throws<ArgumentException>(() => directory.ByDirectoryLevel("year", " "));
    }
}
