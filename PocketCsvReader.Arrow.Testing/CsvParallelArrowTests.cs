using System.Text;
using Apache.Arrow;
using NUnit.Framework;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Arrow.Testing;

[TestFixture]
public class CsvParallelArrowTests
{
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public async Task AsyncBatchesCarryOwnedProvenanceInDeliveryOrder(bool preserveOrder, bool buildOnWorkers)
    {
        var csv = new CsvReaderBuilder()
            .WithDialect(d => d.WithHeader().WithLineTerminator("\n").WithNullSequence("NULL"))
            .WithSchema(s => s.Named().WithField<int>("Id").WithField<string>("Name"))
            .WithProjection("Name", "Id")
            .WithPositionTracking()
            .WithBatchParallelism(2, preserveOrder)
            .Build();
        Func<CancellationToken, ValueTask<Stream>>[] inputs =
        [
            _ => ValueTask.FromResult<Stream>(Input("Id,Name\n1,Ada\n2,Grace\n")),
            _ => ValueTask.FromResult<Stream>(Input("Name,Id\nLinus,3\nNULL,4\nMargaret,5\nAlan,6\nNULL,7\n"))
        ];
        var batches = new List<CsvArrowBatch>();
        try
        {
            await foreach (var batch in csv.ToArrowBatchesAsync(inputs, new ArrowOptions { BatchSize = 3, BuildBatchesOnWorkers = buildOnWorkers }))
                batches.Add(batch);

            Assert.That(batches.Select(batch => batch.Batch.Length), Is.EqualTo(new[] { 3, 3, 1 }));
            var result = batches.SelectMany(batch => batch.Sources.ToArray().Select((source, index) =>
                (source.InputIndex, source.RecordNumber, Id: ((Int32Array)batch.Batch.Column(1)).GetValue(index),
                    Name: ((StringArray)batch.Batch.Column(0)).GetString(index), source.Position))).ToArray();
            var byId = result.OrderBy(row => row.Id).ToArray();
            Assert.That(byId.Select(row => row.Id), Is.EqualTo(Enumerable.Range(1, 7)));
            Assert.That(byId.Select(row => row.Name), Is.EqualTo(new[] { "Ada", "Grace", "Linus", null, "Margaret", "Alan", null }));
            Assert.That(byId.Select(row => row.InputIndex), Is.EqualTo(new[] { 0, 0, 1, 1, 1, 1, 1 }));
            Assert.That(byId.Select(row => row.RecordNumber), Is.EqualTo(new[] { 1L, 2L, 1L, 2L, 3L, 4L, 5L }));
            Assert.That(result.GroupBy(row => row.InputIndex).All(group => group.Select(row => row.RecordNumber)
                .SequenceEqual(Enumerable.Range(1, group.Count()).Select(number => (long)number))), Is.True);
            Assert.That(result.All(row => row.Position?.PhysicalLine == row.RecordNumber + 1), Is.True);
            if (preserveOrder)
                Assert.That(result, Is.EqualTo(byId));
            foreach (var batch in batches)
                Assert.That(batch.Batch.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Name", "Id" }));
        }
        finally
        {
            foreach (var batch in batches)
                batch.Dispose();
        }
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task SharedHeaderAllColumnsPreserveBatchShape(bool ordered, bool asynchronous)
    {
        var csv = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithoutHeaderRepeat().WithLineTerminator("\n").WithNullSequence("NULL"))
            .WithSchema(schema => schema.Named().WithField<int>("Id").WithField<string>("Name"))
            .WithParallelFiles(3, ordered)
            .Build();

        Func<Stream>[] inputs =
        [
            () => Input("Id,Name\n1,Ada\n2,NULL\n"),
            () => Input(""),
            () => Input("3,Lin\n4,Grace\n5,NULL\n")
        ];
        var rows = new List<(int? Id, string? Name, int Input)>();
        var sizes = new List<int>();
        if (asynchronous)
        {
            await foreach (var batch in csv.ToArrowBatchesAsync(inputs, batchSize: 3))
                Check(batch);
        }
        else
        {
            foreach (var batch in csv.ToArrowBatches(inputs, batchSize: 3))
                Check(batch);
        }

        Assert.That(sizes, Is.EqualTo(new[] { 3, 2 }));
        (int? Id, string? Name, int Input)[] expected = [(1, "Ada", 0), (2, null, 0), (3, "Lin", 2), (4, "Grace", 2), (5, null, 2)];
        Assert.That(rows.OrderBy(row => row.Id), Is.EqualTo(expected));
        if (ordered)
            Assert.That(rows, Is.EqualTo(expected));

        void Check(CsvArrowBatch batch)
        {
            using (batch)
            {
                sizes.Add(batch.Batch.Length);
                Assert.That(batch.Batch.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Id", "Name" }));
                var ids = (Int32Array)batch.Batch.Column(0);
                var names = (StringArray)batch.Batch.Column(1);
                for (int i = 0; i < batch.Batch.Length; i++)
                    rows.Add((ids.GetValue(i), names.GetString(i), batch.Sources.Span[i].InputIndex));
            }
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SharedHeaderPreservesTheSchemaOfAShortFirstRow(bool builderOptOut)
    {
        var builder = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithoutHeaderRepeat().WithLineTerminator("\n"))
            .WithSchema(schema => schema.Named().WithField<int>("Id").WithField<string>("Name"))
            .WithParallelFiles(2);
        if (builderOptOut)
            builder.WithoutBuildBatchesOnWorkers();

        using var batch = builder.Build().ToArrowBatches(new Stream[]
        {
            Input("Id,Name\n1\n"),
            Input("2,Lin\n")
        }, new ArrowOptions { BuildBatchesOnWorkers = true }).Single();

        Assert.That(batch.Batch.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Id" }));
        Assert.That(((Int32Array)batch.Batch.Column(0)).Values.ToArray(), Is.EqualTo(new[] { 1, 2 }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SharedHeaderDoesNotShrinkTheLayoutWhenALaterInputStartsWithAShortRow(bool buildOnWorkers)
    {
        var csv = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithoutHeaderRepeat().WithLineTerminator("\n"))
            .WithParserOptimizations(new(ExtendIncompleteRecords: true))
            .WithSchema(schema => schema.Named().WithField<int>("Id").WithField<string>("Name"))
            .WithParallelFiles(2)
            .Build();
        Func<Stream>[] inputs = [() => Input("Id,Name\n1,Ada\n"), () => Input("2\n3,Lin\n")];

        Assert.That(() => csv.ToArrowBatches(inputs, new ArrowOptions { BuildBatchesOnWorkers = buildOnWorkers }).Single(),
            Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void AllColumnsWithRepeatedHeadersKeepTheConsumerLayout()
    {
        var csv = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithLineTerminator("\n"))
            .WithSchema(schema => schema.Named().WithField<string>("Left").WithField<string>("Right"))
            .WithParallelFiles(2)
            .Build();

        using var batch = csv.ToArrowBatches(new Stream[]
        {
            Input("Left,Right\nA,B\n"),
            Input("Right,Left\nC,D\n")
        }).Single();

        Assert.That(batch.Batch.Schema.FieldsList.Select(field => field.Name), Is.EqualTo(new[] { "Left", "Right" }));
        var first = (StringArray)batch.Batch.Column(0);
        Assert.That(new[] { first.GetString(0), first.GetString(1) }, Is.EqualTo(new[] { "A", "C" }));
    }

    [Test]
    public void SyncBatchesKeepGlobalWindowAndGeneratedNumbers()
    {
        var csv = Builder().WithRowNumber().WithSkip(1).WithTake(2).Build();
        using var batch = csv.ToArrowBatches(new Stream[]
        {
            Input("Id\n10\n20\n"),
            Input("Id\n30\n40\n"),
        }, batchSize: 2).Single();

        Assert.That(((Int32Array)batch.Batch.Column("rowNumber")).Values.ToArray(), Is.EqualTo(new[] { 2, 3 }));
        Assert.That(((Int32Array)batch.Batch.Column("Id")).Values.ToArray(), Is.EqualTo(new[] { 20, 30 }));
        Assert.That(batch.Sources.ToArray().Select(source => source.InputIndex), Is.EqualTo(new[] { 0, 1 }));
    }

    [Test]
    public void SyncBatchesUseSharedDefaults()
    {
        var csv = Builder().Build();
        IEnumerable<Func<Stream>> inputs = [() => Input("Id\n1\n"), () => Input("Id\n2\n3\n")];
        using var omitted = csv.ToArrowBatches(inputs).Single();
        using var explicitNull = csv.ToArrowBatches(inputs, options: null).Single();
        using var defaults = csv.ToArrowBatches(inputs, ArrowOptions.Default).Single();

        Assert.That(ArrowOptions.Default.BatchSize, Is.EqualTo(65_536));
        Assert.That(ArrowOptions.Default.BuildBatchesOnWorkers, Is.True);
        Assert.That(((Int32Array)omitted.Batch.Column(0)).Values.ToArray(), Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(((Int32Array)explicitNull.Batch.Column(0)).Values.ToArray(),
            Is.EqualTo(((Int32Array)defaults.Batch.Column(0)).Values.ToArray()));
        Assert.That(omitted.Sources.ToArray(), Is.EqualTo(defaults.Sources.ToArray()));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task StoppingEnumerationReleasesWorkersAndKeepsDeliveredBatch(bool cancel)
    {
        var firstInput = Input("Id\n" + string.Concat(Enumerable.Repeat("10\n", 1_000)));
        var secondInput = Input("Id\n" + string.Concat(Enumerable.Repeat("20\n", 1_000)));
        using var cancellation = new CancellationTokenSource();
        var enumerator = Builder().Build().ToArrowBatchesAsync(
            new Stream[] { firstInput, secondInput }, batchSize: 1, cancellation.Token).GetAsyncEnumerator();
        CsvArrowBatch? batch = null;
        try
        {
            Assert.That(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)), Is.True);
            batch = enumerator.Current;
            if (cancel)
            {
                cancellation.Cancel();
                Assert.That(async () => await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)),
                    Throws.InstanceOf<OperationCanceledException>());
            }
        }
        finally
        {
            await enumerator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }

        using (batch)
            Assert.That(((Int32Array)batch!.Batch.Column(0)).GetValue(0), Is.EqualTo(10));
        Assert.That(firstInput.CanRead || secondInput.CanRead, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CancellingWhileWaitingForAWorkerStopsInputAcquisition(bool sharedHeader)
    {
        var firstInput = Input("Id\n10\n");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var timeout = TimeSpan.FromSeconds(10);
        Func<CancellationToken, ValueTask<Stream>>[] inputs =
        [
            _ => ValueTask.FromResult<Stream>(firstInput),
            async token =>
            {
                waiting.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Stream.Null;
            }
        ];
        await using var batches = Builder(sharedHeader).Build().ToArrowBatchesAsync(
            inputs, batchSize: 2, cancellation.Token).GetAsyncEnumerator();
        var read = batches.MoveNextAsync().AsTask();
        try
        {
            await waiting.Task.WaitAsync(timeout);
        }
        finally
        {
            cancellation.Cancel();
        }

        Assert.That(async () => await read.WaitAsync(timeout), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(firstInput.CanRead, Is.False);
    }

    [Test]
    public async Task WorkerFailurePropagatesWithInputMetadata()
    {
        var firstInput = Input("Id\n10\n");
        Func<CancellationToken, ValueTask<Stream>>[] inputs =
        [
            _ => ValueTask.FromResult<Stream>(firstInput),
            _ => throw new InvalidOperationException("Failed to open")
        ];
        await using var batches = Builder().Build().ToArrowBatchesAsync(inputs, batchSize: 2).GetAsyncEnumerator();

        Assert.That(async () => await batches.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)),
            Throws.TypeOf<IOException>().With.Message.Contains("input 1")
                .And.InnerException.TypeOf<InvalidOperationException>());
        Assert.That(firstInput.CanRead, Is.False);
    }

    private static CsvReaderBuilder Builder(bool sharedHeader = false)
    {
        var builder = new CsvReaderBuilder()
            .WithDialect(dialect => dialect.WithHeader().WithHeaderRepeat(!sharedHeader).WithLineTerminator("\n"))
            .WithSchema(schema => schema.Named().WithField<int>("Id"))
            .WithBatchParallelism(2);

        return sharedHeader ? builder : builder.WithProjection("Id");
    }

    private static MemoryStream Input(string content) => new(Encoding.UTF8.GetBytes(content));
}
