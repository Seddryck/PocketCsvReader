using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public class TypedObjectMappingTests
{
    private static CsvReader Csv() => new(new CsvProfile(',', '"', "\n", true));
    private static MemoryStream Text(string value) => new(Encoding.UTF8.GetBytes(value));

    [Test]
    public async Task ToAsync_TypedMapper_SourceFormsAndCompatibility()
    {
        const string content = "Id,Name\n1,Ada\n2,Grace";
        var source = ReaderSource.From(Encoding.UTF8.GetBytes(content));
        var csv = new CsvReaderBuilder().WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
            .From(source).Build();
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filename, content);
            var expected = csv.To(source, row => row.GetFieldValue<int>("Id")).ToArray();
            using var stream = Text(content);
            Assert.That(await Collect(csv.ToAsync(stream, row => row.GetFieldValue<int>("Id"))), Is.EqualTo(expected));
            Assert.That(stream.CanRead, Is.True);
            Assert.That(await Collect(csv.ToAsync(filename, row => row.GetFieldValue<int>("Id"))), Is.EqualTo(expected));
            Assert.That(await Collect(csv.ToAsync(source, row => row.GetFieldValue<int>("Id"))), Is.EqualTo(expected));
            Assert.That(await Collect(csv.ToAsync(row => row.GetFieldValue<int>("Id"))), Is.EqualTo(expected));
            Assert.That(await Collect(csv.ToAsync<Pair>(source, null)), Is.EqualTo(new[] { new Pair(1, "Ada"), new Pair(2, "Grace") }));
            Assert.That(await Collect(csv.ToAsync<Pair>(filename, spanMapper: null)), Has.Count.EqualTo(2));
            Assert.That(await Collect(csv.ToAsync<Pair>(spanMapper: null)), Has.Count.EqualTo(2));
            Assert.That(await Collect(csv.ToAsync(source, (span, fields) => span.Slice(fields.First().Value.Start, fields.First().Value.Length).ToString())),
                Is.EqualTo(new[] { "1", "2" }));
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public async Task ToAsync_TypedMapper_ConfiguredConversionAndCancellation()
    {
        var csv = new CsvReaderBuilder()
            .WithDialect(d => d.WithHeader().WithLineTerminator("\n"))
            .WithSchema(s => s.Named().WithField<int>("Id", f => f.WithParser((ReadOnlySpan<char> value) => int.Parse(value) * 2)))
            .Build();
        using var stream = Text("Id\n21\n22");
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var sequence = csv.ToAsync(stream, row => { calls++; return row.GetFieldValue<int>("Id"); });
        Assert.That(calls, Is.Zero);
        await using var rows = sequence.GetAsyncEnumerator(stop.Token);
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current, Is.EqualTo(42));
        stop.Cancel();
        Assert.That(async () => await rows.MoveNextAsync(), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(stream.CanRead, Is.True);
    }

    private static async Task<List<T>> Collect<T>(IAsyncEnumerable<T> rows)
    {
        var values = new List<T>();
        await foreach (var row in rows)
            values.Add(row);
        return values;
    }

    [Test]
    public void To_TypedMapper_ZeroTakeRetainsBorrowedStream()
    {
        using var stream = Text("Id\n1");
        var csv = new CsvReaderBuilder().WithTake(0).Build();
        Assert.That(csv.To(stream, row => row.GetFieldValue<int>(0)), Is.Empty);
        Assert.That(stream.CanRead, Is.True);
    }

    [Test]
    public void To_TypedMapper_EnrichesOriginalObjectsByHeader()
    {
        var csv = Csv();
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filename, "Full Name,Extra,ID\nAda,x,101\nGrace,y,102\nKatherine,z,103");
            var people = csv.To(filename, row => new Person
            {
                Id = row.GetFieldValue<int>("ID"),
                Name = row.GetFieldValue<string>("Full Name")
            }).ToDictionary(p => p.Id);

            using var contacts = Text("Email,ID\ngrace@example.com,102\nada@example.com,101");
            var calls = 0;
            var updates = csv.To(contacts, row =>
            {
                calls++;
                var person = people[row.GetFieldValue<int>("ID")];
                person.Email = row.GetFieldValue<string>("Email");
                return person;
            });

            Assert.That(calls, Is.Zero);
            var results = updates.ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(calls, Is.EqualTo(2));
                Assert.That(results[0], Is.SameAs(people[102]));
                Assert.That(results[1], Is.SameAs(people[101]));
                Assert.That(people[102].Email, Is.EqualTo("grace@example.com"));
                Assert.That(people[101].Email, Is.EqualTo("ada@example.com"));
                Assert.That(people[103].Email, Is.Null);
                Assert.That(people[103].Name, Is.EqualTo("Katherine"));
                Assert.That(contacts.CanRead, Is.True);
            });
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void To_TypedMapper_UsesConfiguredConversionAndLeavesStreamOpenOnEarlyDisposal()
    {
        var csv = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader(true).WithLineTerminator("\n"))
            .WithSchema(schema => schema.Named()
                .WithTemporalField<DateOnly>("Date", f => f.WithFormat("dd-MM-yyyy"))
                .WithField<int>("Id", f => f.WithParser((ReadOnlySpan<char> s) => int.Parse(s) * 2)))
            .Build();
        using var stream = Text("Date,Id\n31-12-2020,21\n01-01-2021,22");
        using (var rows = csv.To(stream, row => (row.GetFieldValue<DateOnly>("Date"), row.GetFieldValue<int>(1))).GetEnumerator())
        {
            Assert.That(rows.MoveNext(), Is.True);
            Assert.That(rows.Current, Is.EqualTo((new DateOnly(2020, 12, 31), 42)));
        }

        Assert.That(stream.CanRead, Is.True);
    }

    [Test]
    public void To_ExistingAndSourceOverloads_RemainAvailable()
    {
        var csv = Csv();
        using var first = Text("Id,Name\n1,Ada");
        using var second = Text("Id,Name\n2,Grace");
        using var third = Text("Id,Name\n3,Katherine");
        var filename = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filename, "Id,Name\n4,Alan");
            Assert.That(csv.To<Pair>(first).Single(), Is.EqualTo(new Pair(1, "Ada")));
            Assert.That(csv.To<Pair>(second, null).Single(), Is.EqualTo(new Pair(2, "Grace")));
            Assert.That(csv.To(third, (span, fields) => span.Slice(fields.First().Value.Start, fields.First().Value.Length).ToString()).Single(), Is.EqualTo("3"));
            Assert.That(csv.To<Pair>(filename, null).Single(), Is.EqualTo(new Pair(4, "Alan")));
            Assert.That(csv.To(ReaderSource.File(filename), row => row.GetFieldValue<int>("Id")).Single(), Is.EqualTo(4));
            using (var rows = csv.To(filename, row => row.GetFieldValue<string>("Name")).GetEnumerator())
                Assert.That(rows.MoveNext(), Is.True);
            using var exclusive = File.Open(filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.That(exclusive.CanRead, Is.True);
        }
        finally
        {
            File.Delete(filename);
        }
    }

    [Test]
    public void To_BoundSource_InfersTypedMapperAndRetainsSourceOwnership()
    {
        using var stream = Text("Id,Name\n1,Ada");
        var csv = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithLineTerminator("\n"))
            .From(ReaderSource.From(stream))
            .Build();

        Assert.That(csv.To(row => row.GetFieldValue<int>("Id")).Single(), Is.EqualTo(1));
        Assert.That(stream.CanRead, Is.True);
    }

    public record Pair(int Id, string Name);

    private sealed class Person
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public string? Email { get; set; }
    }
}
