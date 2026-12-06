using System.Text;
using NUnit.Framework;
using PocketCsvReader.KeyValue.Configuration;

namespace PocketCsvReader.KeyValue.Testing;

public class KeyValueInferenceTests
{
    [TestCase(KeyValueFormat.Ltsv, "id:00123\tcount:4\ncount:5\tempty:\n")]
    [TestCase(KeyValueFormat.Logfmt, "id=00123 count=4\ncount=5 empty=\"\"\n")]
    public void SamplesKeysInOrderAndPreservesTextByDefault(KeyValueFormat format, string data)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(data));
        var result = new KeyValueInference(format).Infer(stream);
        Assert.That(stream.Position, Is.Zero);
        Assert.That(result.Columns.Select(column => column.Name), Is.EqualTo(new[] { "id", "count", "empty" }));
        Assert.That(result.Columns.All(column => column.RuntimeType == typeof(string)), Is.True);
        Assert.That(result.Columns[0].MissingCount, Is.EqualTo(1));
        Assert.That(result.Columns[2].EmptyCount, Is.EqualTo(1));

        var typed = new KeyValueInference(format, inferTypes: true).Infer(stream);
        Assert.That(typed.Columns[0].RuntimeType, Is.EqualTo(typeof(string)));
        Assert.That(typed.Columns[1].RuntimeType, Is.EqualTo(typeof(short)));
        var configured = format == KeyValueFormat.Ltsv
            ? new LtsvReaderBuilder().WithInferredSchema(typed).Build()
            : new LogfmtReaderBuilder().WithInferredSchema(typed).Build();
        using var reader = configured.ToDataReader(stream);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.EqualTo("00123"));
        Assert.That(reader.GetValue(1), Is.TypeOf<short>().And.EqualTo((short)4));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.IsDBNull(0), Is.True);
        Assert.That(reader.GetValue(1), Is.TypeOf<short>().And.EqualTo((short)5));
    }
}
