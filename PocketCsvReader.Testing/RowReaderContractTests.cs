using System.Data;
using System.Text;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Testing;

public sealed class RowReaderContractTests
{
    [Test]
    public void SharedMaterializersPreserveParsedValuesAndSourceText()
    {
        IRowReader csv = CreateReader();
        var source = ReaderSource.Text("Id,Name\n007,Ada\n008,NA\n");

        var dictionaries = csv.ToDictionaries(source).ToArray();
        Assert.That(dictionaries[0]["Id"], Is.EqualTo(7));
        Assert.That(dictionaries[1]["Name"], Is.Null);
        Assert.That(csv.ToObjectArrays(source).Last(), Is.EqualTo(new object?[] { 8, null }));
        Assert.That(csv.ToArrayString(source).First(), Is.EqualTo(new[] { "007", "Ada" }));

        object dynamicRow = csv.ToDynamic(source).First();
        Assert.That(((IDictionary<string, object?>)dynamicRow)["Id"], Is.EqualTo(7));

        using var table = csv.ToDataTable(source);
        Assert.That(table.Rows[0]["Id"], Is.EqualTo("007"));
        Assert.That(table.Rows[1]["Name"], Is.SameAs(DBNull.Value));

        Assert.That(csv.To<Customer>(source).ToArray(), Is.EqualTo(new[]
        {
            new Customer(7, "Ada"),
            new Customer(8, null),
        }));
    }

    [Test]
    public void MappingDisposesFactoryInputOnEarlyExitAndFailure()
    {
        IRowReader csv = CreateReader();
        MemoryStream? opened = null;
        var source = ReaderSource.From(() => opened = new MemoryStream(Encoding.UTF8.GetBytes("Id,Name\n7,Ada\n8,Bob\n")));

        var values = csv.MapRows(source, record => record.GetInt32(0));
        Assert.That(opened, Is.Null);
        Assert.That(values.First(), Is.EqualTo(7));
        Assert.That(opened!.CanRead, Is.False);

        Assert.Throws<FormatException>(() => csv.MapRows<int>(source, _ => throw new FormatException()).ToArray());
        Assert.That(opened!.CanRead, Is.False);
    }

    [Test]
    public async Task BoundMappingUsesAsyncReadsAndHonorsCancellation()
    {
        using var text = new AsyncText("Id,Name\n7,Ada\n8,Bob\n");
        IRowReader csv = CreateBuilder().From(ReaderSource.From(text)).Build();
        using var cancellation = new CancellationTokenSource();
        await using var rows = csv.MapRowsAsync(record => record.GetInt32(0), cancellation.Token).GetAsyncEnumerator();
        Assert.That(await rows.MoveNextAsync(), Is.True);
        Assert.That(rows.Current, Is.EqualTo(7));
        cancellation.Cancel();
        Assert.That(async () => await rows.MoveNextAsync(), Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public void DataTableRejectsInputSequencesBeforeOpeningThem()
    {
        IRowReader csv = CreateReader();
        bool opened = false;
        var source = ReaderSource.From(new Func<Stream>[] { () =>
        {
            opened = true;
            return Stream.Null;
        } });

        var error = Assert.Throws<ReaderSourceNotSupportedException>(() => csv.ToDataTable(source));
        Assert.That(error!.Reason, Is.EqualTo(ReaderSourceRejection.RequiresSingleInput));
        Assert.That(opened, Is.False);
    }

    private static IRowReader CreateReader() => CreateBuilder().Build();

    private static CsvReaderBuilder CreateBuilder()
        => new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithLineTerminator("\n"))
            .WithSchema(schema => schema.Indexed().WithField<int>().WithField<string>())
            .WithResource(resource => resource.WithSequence("NA", null));

    public sealed record Customer(int Id, string? Name);

    private sealed class AsyncText(string contents) : TextReader
    {
        private readonly StringReader _inner = new(contents);

        public override int Read(char[] buffer, int index, int count) => throw new NotSupportedException();
        public override int Read(Span<char> buffer) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
