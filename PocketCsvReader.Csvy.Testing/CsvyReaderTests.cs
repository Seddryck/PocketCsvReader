using System.Text;
using NUnit.Framework;
using Packata.DataPackage;
using PocketCsvReader.Frictionless;

namespace PocketCsvReader.Csvy.Testing;

public class CsvyReaderTests
{
    [Test]
    public void ReadsTypedDataAndMetadata()
    {
        const string input = """
            ---
            name: measurements
            dialect:
              delimiter: ";"
              lineTerminator: "\n"
            schema:
              missingValues: ["NA"]
              fields:
                - name: id
                  type: integer
                - name: measured
                  type: date
                  format: "%d/%m/%Y"
                - name: amount
                  type: number
                  decimalChar: ","
                - name: available
                  type: boolean
                  trueValues: ["yes"]
                  falseValues: ["no"]
            ---
            id;measured;amount;available
            12;21/12/2026;3,25;yes
            13;NA;NA;no
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input.ReplaceLineEndings("\n")));
        using var csvy = CsvyReader.Open(stream);
        var reader = csvy.DataReader;
        Assert.That(csvy.Metadata.Name, Is.EqualTo("measurements"));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(12));
        Assert.That(reader.GetValue(1), Is.EqualTo(new DateOnly(2026, 12, 21)));
        Assert.That(reader.GetDecimal(2), Is.EqualTo(3.25m));
        Assert.That(reader.GetBoolean(3), Is.True);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.IsDBNull(1), Is.True);
        Assert.That(reader.IsDBNull(2), Is.True);
        Assert.That(reader.GetBoolean(3), Is.False);
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public void CommentedHeaderAndNonSeekableStreamPreservePayload()
    {
        const string input = "# ---\r\n# title: Example\r\n# ---\r\na,b\r\nfirst,second\r\nthird,fourth\r\n";
        using var stream = new ForwardOnlyStream(Encoding.UTF8.GetBytes(input));
        using (var csvy = CsvyReader.Open(stream, leaveOpen: true))
        {
            Assert.That(csvy.Metadata.Title, Is.EqualTo("Example"));
            var reader = csvy.DataReader;
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("first"));
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("third"));
            Assert.That(reader.Read(), Is.False);
        }
        Assert.That(stream.CanRead, Is.True);
    }

    [TestCase("a,b\r\n1,2")]
    [TestCase("---\r\nname: test\r\n")]
    public void RejectsMalformedFrontMatter(string input)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        Assert.Throws<InvalidDataException>(() => CsvyReader.Open(stream));
    }

    [TestCase(FieldsMatching.Exact)]
    [TestCase(FieldsMatching.Equal)]
    public void AdapterMapsHeaderlessDialect(FieldsMatching fieldsMatch)
    {
        var profile = FrictionlessProfile.Create(new Resource
        {
            Dialect = new TableDelimitedDialect { Header = false, Delimiter = "|" },
            Schema = new Schema { FieldsMatch = fieldsMatch, Fields = [new IntegerField { Name = "count" }] }
        });
        Assert.That(profile.Dialect.Header, Is.False);
        Assert.That(profile.Dialect.Delimiter, Is.EqualTo('|'));
        Assert.That(profile.Schema!.IsMatchingByIndex, Is.True);
        Assert.That(profile.Schema.Fields[0].Name, Is.EqualTo("count"));
        Assert.That(profile.Schema.Fields[0].RuntimeType, Is.EqualTo(typeof(int)));
    }

    [Test]
    public void ReadsLfPayloadWhenDialectIsOmitted()
    {
        const string input = "---\nname: test\n---\nname,value\nfirst,1\nsecond,2\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var csvy = CsvyReader.Open(stream);
        Assert.That(csvy.DataReader.Read(), Is.True);
        Assert.That(csvy.DataReader.GetString(0), Is.EqualTo("first"));
        Assert.That(csvy.DataReader.Read(), Is.True);
        Assert.That(csvy.DataReader.GetString(0), Is.EqualTo("second"));
        Assert.That(csvy.DataReader.Read(), Is.False);
    }

    [Test]
    public void RejectsUnsupportedMultiCharacterDelimiter()
    {
        Assert.Throws<NotSupportedException>(() =>
            FrictionlessProfile.MapDialect(new TableDelimitedDialect { Delimiter = "||" }));
    }

    [TestCase("\n", 1, false)]
    [TestCase("\n", 2, true)]
    [TestCase("\r\n", 2, false)]
    [TestCase("\r", 1, true)]
    [TestCase("\n", 0, true)]
    public void SkipsOnlyInitialEmptyLines(string lineTerminator, int emptyLines, bool forwardOnly)
    {
        var input = string.Join(lineTerminator, new[] { "---", "name: example", "---" })
            + string.Concat(Enumerable.Repeat(lineTerminator, emptyLines + 1))
            + string.Join(lineTerminator, new[] { "name", "first", "", "third" });
        var bytes = Encoding.UTF8.GetBytes(input);
        using Stream stream = forwardOnly ? new ForwardOnlyStream(bytes) : new MemoryStream(bytes);
        using var csvy = CsvyReader.Open(stream);
        var reader = csvy.DataReader;

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetName(0), Is.EqualTo("name"));
        Assert.That(reader.GetString(0), Is.EqualTo("first"));
        Assert.That(reader.Read(), Is.True, "An empty record within the payload must still be read.");
        Assert.That(reader.GetString(0), Is.Empty);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo("third"));
        Assert.That(reader.Read(), Is.False);
    }

    [TestCase(false, 0, false)]
    [TestCase(false, 2, true)]
    [TestCase(true, 0, true)]
    [TestCase(true, 2, false)]
    public async Task HeaderlessSchemaNamesAndTypesAreUsed(bool forwardOnly, int emptyLines, bool asyncRead)
    {
        const string frontMatter = """
            ---
            dialect:
              header: false
              delimiter: ";"
              lineTerminator: "\n"
            schema:
              fields:
                - name: id
                  type: integer
                - name: amount
                  type: number
                  decimalChar: ","
            ---
            """;
        var input = frontMatter.ReplaceLineEndings("\n") + new string('\n', emptyLines + 1) + "1;2,5\n2;4,3\n";
        var bytes = Encoding.UTF8.GetBytes(input);
        using Stream stream = forwardOnly ? new ForwardOnlyStream(bytes) : new MemoryStream(bytes);
        using var csvy = CsvyReader.Open(stream);
        var reader = csvy.DataReader;

        async Task<bool> Read() => asyncRead ? await reader.ReadAsync() : reader.Read();

        Assert.That(await Read(), Is.True);
        Assert.That(reader.GetName(0), Is.EqualTo("id"));
        Assert.That(reader.GetOrdinal("amount"), Is.EqualTo(1));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(int)));
        Assert.That(reader.GetFieldType(1), Is.EqualTo(typeof(decimal)));
        Assert.That(reader.GetInt32(0), Is.EqualTo(1));
        Assert.That(reader.GetDecimal(1), Is.EqualTo(2.5m));
        Assert.That(await Read(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(2));
        Assert.That(reader.GetDecimal(1), Is.EqualTo(4.3m));
        Assert.That(await Read(), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void HeaderlessWithoutSchemaStillGeneratesNames(bool leadingEmptyLine)
    {
        var input = "---\ndialect:\n  header: false\n  lineTerminator: \"\\n\"\n---\n"
            + (leadingEmptyLine ? "\n" : "") + "one,two\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var csvy = CsvyReader.Open(stream);
        var reader = csvy.DataReader;
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetName(0), Is.EqualTo("field_0"));
        Assert.That(reader.GetName(1), Is.EqualTo("field_1"));
        Assert.That(reader.GetString(0), Is.EqualTo("one"));
        Assert.That(reader.GetString(1), Is.EqualTo("two"));
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public void OnlyEmptyLinesAfterFrontMatterReturnsNoRecords()
    {
        using var stream = new ForwardOnlyStream(Encoding.UTF8.GetBytes("---\nname: example\n---\n\n\n"));
        using var csvy = CsvyReader.Open(stream);
        Assert.That(csvy.DataReader.Read(), Is.False);
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
    }
}
