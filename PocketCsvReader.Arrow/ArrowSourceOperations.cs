using System.Runtime.CompilerServices;
using Apache.Arrow;
using Apache.Arrow.Ipc;

namespace PocketCsvReader.Arrow;

internal static class ArrowSourceOperations
{
    internal static IEnumerable<RecordBatch> Batches(ReaderSource source, string reader, bool allowsText,
        Func<ReaderSource.Input, bool, CancellationToken, ValueTask<IArrowArrayStream>> open)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate(reader, allowsText, useAsync: false);
        return Read();

        IEnumerable<RecordBatch> Read()
        {
            using var inputs = source.Discover();
            while (inputs.Next(false, reader, default).GetAwaiter().GetResult() is { } input)
            {
                input.Validate(reader, allowsText, useAsync: false);
                using var stream = open(input, false, default).GetAwaiter().GetResult();
                while (stream.ReadNextRecordBatchAsync().GetAwaiter().GetResult() is { } batch)
                    yield return batch;
            }
        }
    }

    internal static async IAsyncEnumerable<RecordBatch> BatchesAsync(ReaderSource source, string reader, bool allowsText,
        Func<ReaderSource.Input, bool, CancellationToken, ValueTask<IArrowArrayStream>> open,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate(reader, allowsText, useAsync: true);
        using var inputs = source.Discover();
        while (await inputs.Next(true, reader, cancellationToken).ConfigureAwait(false) is { } input)
        {
            input.Validate(reader, allowsText, useAsync: true);
            using var stream = await open(input, true, cancellationToken).ConfigureAwait(false);
            while (await stream.ReadNextRecordBatchAsync(cancellationToken).ConfigureAwait(false) is { } batch)
                yield return batch;
        }
    }
}
