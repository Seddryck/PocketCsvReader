using System.Text;
using NUnit.Framework;
using Packata.DataPackage;
using PocketCsvReader.Frictionless;

namespace PocketCsvReader.Csvy.Testing;

public class CsvyReaderTests
{
    private const string TypedInput = "---\nname: measurements\ndialect:\n  delimiter: ';'\n  lineTerminator: \"\\n\"\nschema:\n  fields:\n    - name: id\n      type: integer\n    - name: amount\n      type: number\n      decimalChar: ','\n---\n\nid;amount\n1;2,5\n2;4,3\n";

    [Test]
    public async Task MapsTypedRowsThroughSharedSources()
    {
        var source = ReaderSource.From(Encoding.UTF8.GetBytes(TypedInput));
        using var reader = new CsvyReader(source);
        var expected = new[] { new Measurement(1, 2.5m), new Measurement(2, 4.3m) };
        Assert.That(reader.To<Measurement>().ToArray(), Is.EqualTo(expected));
        Assert.That(await Collect(reader.ToAsync<Measurement>()), Is.EqualTo(expected));
        Assert.That(await Collect(reader.ToAsync(source, row => new Measurement(row.GetFieldValue<int>("id"), row.GetFieldValue<decimal>("amount")))),
            Is.EqualTo(expected));

        var combined = ReaderSource.From(new[] { source, ReaderSource.Text(TypedInput) });
        Assert.That(await Collect(reader.ToAsync(combined, row => row.GetFieldValue<int>("id"))), Is.EqualTo(new[] { 1, 2, 1, 2 }));
        Assert.That(await Collect(reader.ToAsync<Measurement>(combined)), Is.EqualTo(expected.Concat(expected)));
    }

    [Test]
    public async Task SourceMappingHonorsConfiguredEncoding()
    {
        var source = ReaderSource.From(Encoding.Latin1.GetBytes("---\nname: example\n---\nname\ncafé\n"));
        using var reader = new CsvyReader(source, Encoding.Latin1);
        Assert.That(reader.To(row => row.GetString(0)).Single(), Is.EqualTo("café"));
        Assert.That(await Collect(reader.ToAsync(row => row.GetString(0))), Is.EqualTo(new[] { "café" }));
    }

    [TestCase("\n")]
    [TestCase("\r\n")]
    [TestCase("\r")]
    public async Task OpenAsync_UsesOnlyAsyncIoAndRetainsPayload(string terminator)
    {
        var content = ("# ---\n# name: example\n# ---\n\nname,value\nfirst,1\nsecond,2\n").ReplaceLineEndings(terminator);
        using var stream = new AsyncInput(content, 3);
        await using var opened = await CsvyReader.OpenAsync(stream, leaveOpen: true);
        Assert.That(opened.Metadata.Name, Is.EqualTo("example"));
        Assert.That(await Collect(opened.ToAsync(row => row.GetString(0))), Is.EqualTo(new[] { "first", "second" }));
        Assert.That(stream.CanRead, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ToAsync_EarlyDisposalHonorsOwnership(bool leaveOpen)
    {
        using var stream = new AsyncInput(TypedInput, 179);
        using var reader = new CsvyReader();
        await using (var rows = reader.ToAsync(stream, row => row.GetFieldValue<int>("id"), leaveOpen).GetAsyncEnumerator())
        {
            Assert.That(await rows.MoveNextAsync(), Is.True);
            Assert.That(rows.Current, Is.EqualTo(1));
        }
        Assert.That(stream.CanRead, Is.EqualTo(leaveOpen));
    }

    [TestCase("---\nname: incomplete\n")]
    [TestCase("---\nname: [unclosed\n---\n")]
    public void OpenAsync_FailureDisposesOwnedInput(string content)
    {
        using var stream = new AsyncInput(content, 7);
        Assert.That(async () => await CsvyReader.OpenAsync(stream), Throws.Exception);
        Assert.That(stream.CanRead, Is.False);
    }

    [TestCase("---\nname: incomplete\n")]
    [TestCase("---\nname: example\n---\nname,value\nfirst,1\n")]
    public async Task ToAsync_ForwardsCancellationDuringInput(string prefix)
    {
        using var stream = new AsyncInput(prefix, 16, blockAtEnd: true);
        using var stop = new CancellationTokenSource();
        var reader = new CsvyReader(ReaderSource.From(stream, leaveOpen: false));
        await using var rows = reader.ToAsync(row => row.GetString(0)).GetAsyncEnumerator(stop.Token);
        var pending = rows.MoveNextAsync().AsTask();
        await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        Assert.That(async () => await pending, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(stream.CanRead, Is.False);
    }

    private static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> rows)
    {
        var values = new List<T>();
        await foreach (var row in rows)
            values.Add(row);
        return values;
    }

    public record Measurement(int Id, decimal Amount);

    private sealed class AsyncInput(string content, int chunkSize, bool blockAtEnd = false) : Stream
    {
        private readonly MemoryStream _input = new(Encoding.UTF8.GetBytes(content));
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => _input.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("Synchronous read used.");
        public override int Read(Span<byte> buffer) => throw new InvalidOperationException("Synchronous read used.");
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = _input.Read(buffer.Span[..Math.Min(chunkSize, buffer.Length)]);
            if (count == 0 && blockAtEnd)
            {
                Blocked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return count;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) _input.Dispose();
            base.Dispose(disposing);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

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
