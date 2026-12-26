using System.Text;
using NUnit.Framework;
using PocketCsvReader.KeyValue.Configuration;

namespace PocketCsvReader.KeyValue.Testing;

public class ParsedRowsTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void ParsedRows_PreserveRecordOrderAndNames(bool logfmt)
    {
        const string ltsv = "id:1\tname:Ada\nname:Grace\tid:2";
        const string log = "id=1 name=Ada\nname=Grace id=2";
        using var arraysStream = new MemoryStream(Encoding.UTF8.GetBytes(logfmt ? log : ltsv));
        using var dictionariesStream = new MemoryStream(Encoding.UTF8.GetBytes(logfmt ? log : ltsv));
        var arrays = logfmt ? new LogfmtReaderBuilder().Build().ToObjectArrays(ReaderSource.From(arraysStream, leaveOpen: false))
            : new LtsvReaderBuilder().Build().ToObjectArrays(ReaderSource.From(arraysStream, leaveOpen: false));
        var dictionaries = (logfmt ? new LogfmtReaderBuilder().Build().ToDictionaries(ReaderSource.From(dictionariesStream, leaveOpen: false))
            : new LtsvReaderBuilder().Build().ToDictionaries(ReaderSource.From(dictionariesStream, leaveOpen: false))).ToArray();
        Assert.That(arrays, Is.EqualTo(new[] { new[] { "1", "Ada" }, new[] { "Grace", "2" } }));
        Assert.That(dictionaries[0]["id"], Is.EqualTo("1"));
        Assert.That(dictionaries[1]["id"], Is.EqualTo("2"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReaderSourceOutputs_PreserveNamedValues(bool logfmt)
    {
        var source = ReaderSource.Text(logfmt ? "name=Ada\n" : "name:Ada\n");
        IRowReader direct = logfmt ? new LogfmtReaderBuilder().Build() : new LtsvReaderBuilder().Build();
        IRowReader bound = logfmt ? new LogfmtReaderBuilder().From(source).Build() : new LtsvReaderBuilder().From(source).Build();
        Assert.That(direct.ToDictionaries(source).Single()["name"], Is.EqualTo("Ada"));

        await using var rows = bound.ToDictionariesAsync().GetAsyncEnumerator();
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current["name"], Is.EqualTo("Ada"));
        Assert.That(await rows.MoveNextAsync(), Is.False);
    }
}
