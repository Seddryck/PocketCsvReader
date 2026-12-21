namespace PocketCsvReader;

internal static class ReaderSourceOperations
{
    internal static FlatFileBatchDataReader CreateBatch(ReaderSource source, string reader, bool allowsText,
        Func<ReaderSource.Input, Stream?, IAsyncDataReader> create, RecordWindow? window = null, bool seekable = false)
        => CreateBatch(source, reader, allowsText, (input, stream, _, _) => new(create(input, stream)), window, seekable);

    internal static FlatFileBatchDataReader CreateBatch(ReaderSource source, string reader, bool allowsText,
        Func<ReaderSource.Input, Stream?, bool, CancellationToken, ValueTask<IAsyncDataReader>> create,
        RecordWindow? window = null, bool seekable = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate(reader, allowsText, useAsync: true);
        ReaderSource.Cursor? inputs = null;
        return new FlatFileBatchDataReader(OpenNext, window, () => inputs?.Dispose(), source.RejectSynchronousRead(reader));

        async ValueTask<FlatFileBatchDataReader.Input?> OpenNext(bool useAsync, CancellationToken token)
        {
            inputs ??= source.Discover();
            if (await inputs.Next(useAsync, reader, token).ConfigureAwait(false) is not { } input)
                return null;

            input.Validate(reader, allowsText, useAsync);
            IAsyncDataReader rows = input.OpenText is not null
                ? await create(input, null, useAsync, token).ConfigureAwait(false)
                : await UseBytes(input, reader, useAsync, seekable, token,
                    stream => create(input, stream, useAsync, token)).ConfigureAwait(false);
            return new(rows, new ReaderSourceInfo(input.Path, input.Partition));
        }
    }

    internal static T Open<T>(ReaderSource source, string reader, Func<Stream, T> open, bool seekable = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        var input = source.GetSingle(reader, allowsText: false, useAsync: false);
        return UseBytes(input, reader, false, seekable, default, stream => new ValueTask<T>(open(stream)))
            .GetAwaiter().GetResult();
    }

    internal static ValueTask<T> OpenAsync<T>(ReaderSource source, string reader,
        Func<Stream, CancellationToken, ValueTask<T>> open, CancellationToken token, bool seekable = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        var input = source.GetSingle(reader, allowsText: false, useAsync: true);
        return UseBytes(input, reader, true, seekable, token, stream => open(stream, token));
    }

    // A successful consumer owns its stream. A failed initialization closes the input.
    internal static async ValueTask<T> UseBytes<T>(ReaderSource.Input input, string reader,
        bool useAsync, bool seekable, CancellationToken token, Func<Stream, ValueTask<T>> open)
    {
        var stream = await input.OpenBytes(reader, useAsync, seekable, token).ConfigureAwait(false);
        try
        {
            return await open(stream).ConfigureAwait(false);
        }
        catch
        {
            if (useAsync)
                await stream.DisposeAsync().ConfigureAwait(false);
            else
                stream.Dispose();
            throw;
        }
    }
}
