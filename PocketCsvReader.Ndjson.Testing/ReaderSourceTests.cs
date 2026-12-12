using NUnit.Framework;
using PocketCsvReader.Ndjson.Configuration;

namespace PocketCsvReader.Ndjson.Testing;

public class ReaderSourceTests
{
    [Test]
    public async Task DirectAndBuilderSourcesUseDecodedCharacters()
    {
        using var text = new StringReader("{\"name\":\"élan\"}\n");
        var builder = new NdjsonReaderBuilder();
        var source = ReaderSource.From(text);

        await using (var rows = builder.Build().ToDbDataReader(source))
        {
            Assert.That(await rows.ReadAsync(), Is.True);
            Assert.That(rows["name"], Is.EqualTo("élan"));
        }
        Assert.That(text.Peek(), Is.EqualTo(-1));

        var bound = builder.From(ReaderSource.Text("{\"name\":\"Ada\"}\n")).Build();
        using var boundRows = bound.ToDataReader();
        Assert.That(boundRows.Read(), Is.True);
        Assert.That(boundRows["name"], Is.EqualTo("Ada"));
    }

    [Test]
    public async Task ShapedOutputsFollowEachRowButTablesRequireStableNames()
    {
        var source = ReaderSource.Text("{\"name\":\"Ada\"}\n{\"city\":\"Brussels\"}\n");
        var reader = new NdjsonReaderBuilder().WithDialect(dialect => dialect.WithLineTerminator("\n")).From(source).Build();
        await using var rows = reader.ToDictionariesAsync().GetAsyncEnumerator();
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current.Keys, Is.EqualTo(new[] { "name" }));
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current.Keys, Is.EqualTo(new[] { "city" }));
        Assert.That(() => reader.ToDataTable(), Throws.TypeOf<InvalidDataException>()
            .With.Message.Contains("stable name"));
        Assert.That(() => reader.ToDataTable(DataTableColumnTypes.Schema), Throws.TypeOf<InvalidDataException>()
            .With.Message.Contains("stable name"));
    }
}
