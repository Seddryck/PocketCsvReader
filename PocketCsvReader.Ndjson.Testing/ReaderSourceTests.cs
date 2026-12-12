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
}
