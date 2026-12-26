using System.Text;
using NUnit.Framework;
using PocketCsvReader.WebLogs.Configuration;

namespace PocketCsvReader.WebLogs.Testing;

public class WebLogReaderTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task TypedMapping_UsesConcreteWebLogReaderVariants(bool combined)
    {
        WebLogReader reader = combined ? new CombinedLogReader() : new W3cExtendedLogReader();
        string content = combined
            ? "127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.1\" 200 42 \"-\" \"agent\"\n"
            : "#Version: 1.0\n#Fields: date time sc-status\n2026-01-01 12:00:00 200\n";
        var source = ReaderSource.From(Encoding.UTF8.GetBytes(content));
        int Map(WebLogDataReader row) => row.GetFieldValue<int>(combined ? "StatusCode" : "sc-status");
        Assert.That(reader.To(source, row => Map(row)).Single(), Is.EqualTo(200));
        await using var rows = reader.ToAsync(source, Map).GetAsyncEnumerator();
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current, Is.EqualTo(200));
        Assert.That(await rows.MoveNextAsync(), Is.False);
    }

    [Test]
    public async Task ToAsync_TypedMapper_MatchesSynchronousMapping()
    {
        var reader = new CommonLogReader();
        var source = ReaderSource.From(Encoding.UTF8.GetBytes("127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.1\" 200 42\n"));
        var expected = reader.To(source, row => row.GetFieldValue<int>("StatusCode")).ToArray();
        var actual = new List<int>();
        await foreach (var value in reader.ToAsync(source, row => row.GetFieldValue<int>("StatusCode")))
            actual.Add(value);
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public void To_TypedMapper_FileAndStream()
    {
        var reader = new CommonLogReader();
        const string content = "127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.1\" 200 42\n127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.1\" 404 42\n";
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filename, content);
            Assert.That(reader.To(filename, row => row.GetFieldValue<int>("StatusCode")).ToArray(), Is.EqualTo(new[] { 200, 404 }));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            var values = reader.To(stream, row => row.GetFieldValue<int>("StatusCode"));
            Assert.That(stream.CanRead, Is.True);
            Assert.That(values.ToArray(), Is.EqualTo(new[] { 200, 404 }));
            Assert.That(stream.CanRead, Is.False);
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void ReadSchemaUsesTheCommonLayoutAndReadsOnlyW3cDirectives()
    {
        Assert.That(new CommonLogReader().ReadSchema().Columns.Count, Is.EqualTo(7));
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            "#Version: 1.0\n#Fields: date time c-ip\ninvalid row\n"));
        var result = new W3cExtendedLogReader().ReadSchema(input);

        Assert.That(result.Columns.Select(column => column.Name), Is.EqualTo(new[] { "date", "time", "c-ip" }));
    }

    [Test]
    public async Task ToDbDataReader_ExposesWebLogRecords()
    {
        await using var reader = new CommonLogReader().ToDbDataReader(ReaderSource.From(Text(
            "127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.0\" 200 42\n"), leaveOpen: false));

        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt32(reader.GetOrdinal("StatusCode")), Is.EqualTo(200));
    }

    [Test]
    public async Task CommonLogReader_ReadAsync_AdvancesAndExposesTypedValues()
    {
        await using var reader = new CommonLogReader().ToDataReader(Text(
            "127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.0\" 200 42\n"));

        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt32(reader.GetOrdinal("StatusCode")), Is.EqualTo(200));
        Assert.That(await reader.ReadAsync(), Is.False);
    }

    [Test]
    public void CommonLogReader_ValidRecord_ExposesNamedFieldsAndNulls()
    {
        using var reader = new CommonLogReader().ToDataReader(Text(
            "127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET /apache_pb.gif HTTP/1.0\" 200 2326\n"));

        Assert.That(reader.Read(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reader.FieldCount, Is.EqualTo(7));
            Assert.That(reader.GetName(0), Is.EqualTo("RemoteHost"));
            Assert.That(reader.GetString(reader.GetOrdinal("AuthenticatedUser")), Is.EqualTo("frank"));
            Assert.That(reader.GetString(reader.GetOrdinal("Timestamp")), Is.EqualTo("10/Oct/2000:13:55:36 -0700"));
            Assert.That(reader.GetString(reader.GetOrdinal("Request")), Is.EqualTo("GET /apache_pb.gif HTTP/1.0"));
            Assert.That(reader.GetInt32(reader.GetOrdinal("StatusCode")), Is.EqualTo(200));
            Assert.That(reader.GetInt64(reader.GetOrdinal("ResponseBytes")), Is.EqualTo(2326));
            Assert.That(reader.IsDBNull(reader.GetOrdinal("Identity")), Is.True);
        });
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public void CommonLogReader_MalformedRecord_ReportsLineNumber()
    {
        using var reader = new CommonLogReader().ToDataReader(Text("broken record\n"));

        var exception = Assert.Throws<InvalidDataException>(() => reader.Read());
        Assert.That(exception!.Message, Does.Contain("line 1"));
    }

    [Test]
    public void W3cReader_DirectivesAndRecords_ExposeDynamicSchema()
    {
        const string content = """
            #Software: Microsoft Internet Information Services 10.0
            #Version: 1.0
            #Fields: date time c-ip cs-method cs-uri-stem sc-status sc-bytes
            2026-09-30 12:34:56 192.0.2.1 GET /index.html 200 1234
            2026-09-30 12:35:01 192.0.2.2 GET /missing - -
            """;
        using var reader = new W3cExtendedLogReader().ToDataReader(Text(content));

        Assert.That(reader.Read(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reader.FieldCount, Is.EqualTo(7));
            Assert.That(reader.GetName(2), Is.EqualTo("c-ip"));
            Assert.That(reader.GetString(reader.GetOrdinal("cs-uri-stem")), Is.EqualTo("/index.html"));
            Assert.That(reader.GetInt32(reader.GetOrdinal("sc-status")), Is.EqualTo(200));
            Assert.That(reader.Directives.Select(item => item.Name), Is.EqualTo(new[] { "Software", "Version", "Fields" }));
            Assert.That(reader.Directives[0].Value, Is.EqualTo("Microsoft Internet Information Services 10.0"));
        });

        Assert.That(reader.Read(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reader.IsDBNull(reader.GetOrdinal("sc-status")), Is.True);
            Assert.That(reader.IsDBNull(reader.GetOrdinal("sc-bytes")), Is.True);
        });
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public void W3cReader_DataBeforeFields_ThrowsDiagnostic()
    {
        using var reader = new W3cExtendedLogReader().ToDataReader(Text("2026-09-30 12:34:56\n"));

        var exception = Assert.Throws<InvalidDataException>(() => reader.Read());
        Assert.That(exception!.Message, Does.Contain("#Fields"));
    }

    [Test]
    public void W3cReader_ChangedFieldsDirective_ThrowsDiagnostic()
    {
        using var reader = new W3cExtendedLogReader().ToDataReader(Text(
            "#Fields: date time\n2026-09-30 12:34:56\n#Fields: date c-ip\n2026-09-30 192.0.2.1\n"));

        Assert.That(reader.Read(), Is.True);
        var exception = Assert.Throws<InvalidDataException>(() => reader.Read());
        Assert.That(exception!.Message, Does.Contain("changes the schema"));
    }

    [Test]
    public void W3cReader_RepeatedFieldsDirectiveWithSameSchema_IsAccepted()
    {
        using var reader = new W3cExtendedLogReader().ToDataReader(Text(
            "#Fields: date time\n2026-09-30 12:34:56\n#Fields: date time\n2026-10-01 01:02:03\n"));

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.Read(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(reader.GetString(0), Is.EqualTo("2026-10-01"));
            Assert.That(reader.Directives.Count(item => item.Name == "Fields"), Is.EqualTo(2));
        });
    }

    [Test]
    public void W3cReader_MismatchedFieldCount_ReportsExpectedAndActualCounts()
    {
        using var reader = new W3cExtendedLogReader().ToDataReader(Text(
            "#Fields: date time c-ip\n2026-09-30 12:34:56\n"));

        var exception = Assert.Throws<InvalidDataException>(() => reader.Read());
        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("expected 3 fields"));
            Assert.That(exception.Message, Does.Contain("found 2"));
        });
    }

    [Test]
    public void Builders_CommonConfiguration_PreserveConcreteTypes()
    {
        var common = new CommonLogReaderBuilder()
            .WithParserOptimizations(new ParserOptimizationOptions(BufferSize: 32, RowCountAtStart: true))
            .Build();
        var w3c = new W3cExtendedLogReaderBuilder()
            .WithResource(resource => resource.WithEncoding("utf-8"))
            .Build();

        Assert.Multiple(() =>
        {
            Assert.That(common, Is.TypeOf<CommonLogReader>());
            Assert.That(w3c, Is.TypeOf<W3cExtendedLogReader>());
        });
    }

    [Test]
    public void Readers_OutputArraysTablesAndObjects()
    {
        var common = new CommonLogReader();
        const string line = "127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.1\" 200 42\n";

        var array = common.ToArrayString(ReaderSource.From(Text(line), leaveOpen: false)).Single();
        var table = common.ToDataTable(ReaderSource.From(Text(line), leaveOpen: false));
        var entry = common.To<CommonEntry>(Text(line)).Single();

        Assert.Multiple(() =>
        {
            Assert.That(array[4], Is.EqualTo("GET / HTTP/1.1"));
            Assert.That(table.Rows[0]["StatusCode"], Is.EqualTo("200"));
            Assert.That(entry, Is.EqualTo(new CommonEntry("127.0.0.1", null, "frank", "10/Oct/2000:13:55:36 -0700", "GET / HTTP/1.1", 200, 42)));
        });
    }

    private static MemoryStream Text(string value)
        => new(Encoding.UTF8.GetBytes(value));

    public sealed record CommonEntry(
        string RemoteHost,
        string? Identity,
        string AuthenticatedUser,
        string Timestamp,
        string Request,
        int StatusCode,
        long ResponseBytes);

    [TestCase("common", "StatusCode")]
    [TestCase("combined", "StatusCode")]
    [TestCase("w3c", "sc-status")]
    public async Task ReaderSourceOutputs_PreserveEachLogLayout(string format, string column)
    {
        const string common = "127.0.0.1 - frank [10/Oct/2000:13:55:36 -0700] \"GET / HTTP/1.0\" 200 42";
        var source = ReaderSource.Text(format switch
        {
            "common" => common + "\n",
            "combined" => common + " \"-\" \"agent\"\n",
            _ => "#Fields: date time sc-status\n2026-09-30 12:34:56 200\n",
        });
        (IRowReader Direct, IRowReader Bound) readers = format switch
        {
            "common" => (new CommonLogReader(), new CommonLogReaderBuilder().From(source).Build()),
            "combined" => (new CombinedLogReader(), new CombinedLogReaderBuilder().From(source).Build()),
            _ => (new W3cExtendedLogReader(), new W3cExtendedLogReaderBuilder().From(source).Build()),
        };

        var value = readers.Direct.ToDictionaries(source).Single()[column];
        Assert.That(value, Is.Not.Null);
        await using var rows = readers.Bound.ToDictionariesAsync().GetAsyncEnumerator();
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current[column], Is.EqualTo(value));
        Assert.That(await rows.MoveNextAsync(), Is.False);
    }
}
