using System.Data;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace PocketCsvReader;

public partial class CsvReader
{
    // Keep an inexpensive first handoff and enough queued results for later
    // partitions to make progress while the consumer drains the first.
    private const int PartitionFirstBatchSize = 64;
    private const int PartitionBatchSize = 4096;
    private const int PartitionQueueCapacity = 8;

    /// <summary>Maps a local CSV file using independent partitions and returns the mapped rows in file order.</summary>
    /// <remarks>Eligible uncompressed UTF-8 files use native byte readers. Other encodings and profiles that
    /// require file-wide row state use one sequential reader. The callback and any custom parsers it calls
    /// must be thread-safe. The current record is borrowed for the duration of the callback.</remarks>
    public IEnumerable<T> MapPartitionedRows<T>(string filename, Func<IDataRecord, T> map,
        int maxDegreeOfParallelism = 4, CancellationToken cancellationToken = default)
    {
        ValidatePartitionMapping(filename, map, maxDegreeOfParallelism);
        return Read();

        IEnumerable<T> Read()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (maxDegreeOfParallelism > 1 && CsvFilePartitions.Supports(Profile))
            {
                using var file = OpenPartitionFile(filename, useAsync: false);
                var bounds = Wait(CsvFilePartitions.FindAsync(file, Profile.Dialect,
                    maxDegreeOfParallelism, useAsync: false, cancellationToken));
                if (bounds is { Count: > 2 })
                {
                    foreach (var value in ReadBatchValues(
                        ReadOrderedPartitions(file, bounds, map, useAsync: false, cancellationToken), cancellationToken))
                        yield return value;
                    yield break;
                }
            }

            using var reader = ToDataReader(filename);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!reader.Read())
                    yield break;
                yield return map(reader);
            }
        }
    }

    /// <summary>Asynchronously reads independent partitions of a local CSV file and returns mapped rows in file order.</summary>
    /// <inheritdoc cref="MapPartitionedRows{T}(string,Func{IDataRecord,T},int,CancellationToken)" path="/remarks"/>
    public IAsyncEnumerable<T> MapPartitionedRowsAsync<T>(string filename, Func<IDataRecord, T> map,
        int maxDegreeOfParallelism = 4, CancellationToken cancellationToken = default)
    {
        ValidatePartitionMapping(filename, map, maxDegreeOfParallelism);
        return Read(cancellationToken);

        async IAsyncEnumerable<T> Read([EnumeratorCancellation] CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (maxDegreeOfParallelism > 1 && CsvFilePartitions.Supports(Profile))
            {
                using var file = OpenPartitionFile(filename, useAsync: true);
                var bounds = await CsvFilePartitions.FindAsync(file, Profile.Dialect,
                    maxDegreeOfParallelism, useAsync: true, token).ConfigureAwait(false);
                if (bounds is { Count: > 2 })
                {
                    await foreach (var value in ReadPartitionValuesAsync(file, bounds, map, token).ConfigureAwait(false))
                        yield return value;
                    yield break;
                }
            }

            await using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
            await using var reader = new CsvDataReader(stream, Profile, leaveOpen: true);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
                yield return map(reader);
        }
    }

    private async IAsyncEnumerable<T> ReadPartitionValuesAsync<T>(SafeFileHandle file, List<long> bounds,
        Func<IDataRecord, T> map, [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var batch in ReadOrderedPartitions(file, bounds, map, useAsync: true, token).ConfigureAwait(false))
        {
            for (int i = 0; i < batch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                yield return batch.Values[i];
            }
        }
    }

    private static void ValidatePartitionMapping<T>(string filename, Func<IDataRecord, T> map, int maxDegreeOfParallelism)
    {
        ArgumentException.ThrowIfNullOrEmpty(filename);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, 1);
    }

    private static SafeFileHandle OpenPartitionFile(string filename, bool useAsync)
        => File.OpenHandle(filename, FileMode.Open, FileAccess.Read, FileShare.Read,
            useAsync ? FileOptions.Asynchronous : FileOptions.None);

    private async IAsyncEnumerable<RowWorkResult<T>> ReadOrderedPartitions<T>(SafeFileHandle file, List<long> bounds,
        Func<IDataRecord, T> map, bool useAsync, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        var headers = new TaskCompletionSource<string[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = new List<Task>(bounds.Count - 1);
        var outputs = new List<Channel<RowWorkResult<T>>>(bounds.Count - 1);
        try
        {
            for (int i = 0; i < bounds.Count - 1; i++)
            {
                var output = Channel.CreateBounded<RowWorkResult<T>>(new BoundedChannelOptions(PartitionQueueCapacity)
                {
                    SingleReader = true,
                    SingleWriter = true,
                });
                outputs.Add(output);
                var range = new PartitionRange(bounds[i], bounds[i + 1], IsFirst: i == 0);
                // Every producer must run its completion logic, even if cancellation has already started.
                workers.Add(Task.Run(() => ProducePartition(file, range, headers, output.Writer, map, useAsync, token),
                    CancellationToken.None));
            }

            foreach (var output in outputs)
            {
                await foreach (var batch in output.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    yield return batch;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            // The caller owns the shared handle until every partition is done.
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
    }

    private readonly record struct PartitionRange(long Start, long End, bool IsFirst);

    private async Task ProducePartition<T>(SafeFileHandle file, PartitionRange range,
        TaskCompletionSource<string[]?> headers, ChannelWriter<RowWorkResult<T>> output,
        Func<IDataRecord, T> map, bool useAsync, CancellationToken token)
    {
        bool publishHeaders = range.IsFirst;
        Exception? error = null;
        T[]? values = null;
        int count = 0;
        try
        {
            var inherited = publishHeaders ? null : await headers.Task.WaitAsync(token).ConfigureAwait(false);
            if (!publishHeaders && inherited is null)
                return;

            using var input = new CsvPartitionStream(file, range.Start, range.End);
            await using var reader = new CsvDataReader(input, Profile);
            if (inherited is not null)
                reader.SetHeaders(inherited);

            int batchSize = PartitionFirstBatchSize;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool hasRow = await ReadRow(reader, useAsync, token).ConfigureAwait(false);
                if (publishHeaders)
                {
                    // A long header can occupy the entire first range.
                    headers.TrySetResult(reader.SourceHeaders);
                    publishHeaders = false;
                }
                if (!hasRow)
                    break;

                values ??= new T[batchSize];
                values[count] = map(reader);
                count++;
                if (count != values.Length)
                    continue;

                await output.WriteAsync(new(values, count), token).ConfigureAwait(false);
                values = null;
                count = 0;
                batchSize = PartitionBatchSize;
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                error = ex;
        }
        finally
        {
            if (publishHeaders)
                headers.TrySetResult(null);
            await CompletePartition(output, values, count, error, token).ConfigureAwait(false);
        }
    }
    private static async Task CompletePartition<T>(ChannelWriter<RowWorkResult<T>> output, T[]? values,
        int count, Exception? error, CancellationToken token)
    {
        try
        {
            if (count != 0 && !token.IsCancellationRequested)
                await output.WriteAsync(new(values!, count), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The consumer has stopped and will no longer drain the channel.
        }
        finally
        {
            output.TryComplete(error);
        }
    }
}
