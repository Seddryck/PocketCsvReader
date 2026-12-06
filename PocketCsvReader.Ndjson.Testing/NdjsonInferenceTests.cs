using System.Text;
using NUnit.Framework;
using PocketCsvReader.Ndjson.Configuration;

namespace PocketCsvReader.Ndjson.Testing;

public class NdjsonInferenceTests
{
    [Test]
    public void ReplaysForwardOnlyInputAndProjectsTheSampledColumns()
    {
        using var source = new ForwardOnlyStream(Encoding.UTF8.GetBytes(
            "{\"id\":42,\"active\":true,\"text\":\"\"}\n" +
            "{\"id\":43,\"active\":null,\"text\":\"1\"}\n" +
            "{\"id\":44}\n{\"late\":true,\"id\":45,\"active\":false}\n"));
        var (result, input) = new NdjsonInference(new() { MaximumRecords = 3 }).InferAndReplay(source);
        using var replay = input;
        Assert.That(result.SampledRecordCount, Is.EqualTo(3));
        Assert.That(result.Columns.Select(column => column.Name), Is.EqualTo(new[] { "id", "active", "text" }));
        Assert.That(result.Columns[1], Is.EqualTo(new InferredColumn("active", typeof(bool), true, 1, 1, 0, 1)));
        Assert.That(result.Columns[2], Is.EqualTo(new InferredColumn("text", typeof(string), true, 1, 0, 1, 1)));

        using var reader = new NdjsonReaderBuilder().WithInferredSchema(result).Build().ToDataReader(replay);
        for (var id = 42; id <= 45; id++)
        {
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.FieldCount, Is.EqualTo(3));
            Assert.That(reader.GetValue(0), Is.TypeOf<int>().And.EqualTo(id));
            Assert.That(reader.IsDBNull(1), Is.EqualTo(id is 43 or 44));
        }
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public void ReachingTheByteLimitRestoresASeekableInput()
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("{\"id\":42}\n"));
        Assert.That(() => new NdjsonInference(new() { MaximumBytes = 5 }).Infer(source),
            Throws.TypeOf<InvalidDataException>());
        Assert.That(source.Position, Is.Zero);
    }

    [Test]
    public void EmptyPropertyNamesAndExplicitTypesCanBeProjected()
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("{\"\":42}\r\n{}\r\n"));
        var result = new NdjsonInference().Infer(source);
        var configured = new NdjsonReaderBuilder()
            .WithSchema(schema => schema.Indexed().WithField<string>())
            .WithInferredSchema(result)
            .Build();
        using var reader = configured.ToDataReader(source);

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetName(0), Is.Empty);
        Assert.That(reader.GetValue(0), Is.EqualTo("42"));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.IsDBNull(0), Is.True);
    }

    private sealed class ForwardOnlyStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    }
}
