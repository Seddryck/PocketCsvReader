using System.Runtime.InteropServices;

namespace PocketCsvReader;

/// <summary>Describes one input or an ordered sequence of inputs for a format reader.</summary>
/// <remarks>Factories are lazy. Reusing an already-open handle continues from its current position.
/// A reader owns factory-created inputs and honors the leave-open setting for supplied handles.</remarks>
public sealed class ReaderSource
{
    private readonly Input? _single;
    private readonly Func<Cursor>? _discover;
    private readonly bool _asyncDiscovery;

    private ReaderSource(Input single) => _single = single;

    private ReaderSource(Func<Cursor> discover, bool asyncDiscovery = false)
        => (_discover, _asyncDiscovery) = (discover, asyncDiscovery);

    public static ReaderSource File(string path) => new(FileInput(path));

    public static ReaderSource Files(IEnumerable<string> paths)
        => Sequence(paths, FileInput);

    public static ReaderSource Text(string contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        return new(new Input("text", OpenText: () => new StringReader(contents)));
    }

    public static ReaderSource From(ReadOnlyMemory<byte> bytes)
    {
        // Snapshot non-array-backed memory. MemoryStream can read an array segment directly.
        if (!MemoryMarshal.TryGetArray(bytes, out var array) || array.Array is null)
            array = new ArraySegment<byte>(bytes.ToArray());
        return new(new Input("bytes", OpenStream: _ => new(new MemoryStream(
            array.Array!, array.Offset, array.Count, writable: false))));
    }

    public static ReaderSource From(Stream stream, bool leaveOpen = true)
        => new(StreamInput(stream, leaveOpen));

    public static ReaderSource From(TextReader reader, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new(new Input("text reader", OpenText: () => reader, LeaveTextOpen: leaveOpen));
    }

    public static ReaderSource From(Func<Stream> open) => new(FactoryInput(open));

    public static ReaderSource From(Func<CancellationToken, ValueTask<Stream>> openAsync)
        => new(AsyncFactoryInput(openAsync));

    public static ReaderSource From(IEnumerable<Stream> streams, bool leaveOpen = true)
        => Sequence(streams, stream => StreamInput(stream, leaveOpen));

    public static ReaderSource From(IEnumerable<Func<Stream>> openers)
        => openers is global::PocketCsvReader.From.GlobFactories glob
            ? Files(glob.Paths)
            : Sequence(openers, FactoryInput);

    public static ReaderSource From(IEnumerable<Func<CancellationToken, ValueTask<Stream>>> openers)
        => Sequence(openers, AsyncFactoryInput, asyncOnly: true);

    public static ReaderSource From<TPartition>(IEnumerable<PartitionedFile<TPartition>> files)
        => Sequence(files, file =>
        {
            ArgumentNullException.ThrowIfNull(file);
            return file.Opener is { } open
                ? FactoryInput(open) with { Path = file.Path, Partition = file.Partition }
                : FileInput(file.Path) with { Partition = file.Partition };
        });

    public static ReaderSource From(IEnumerable<ReaderSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return new(() =>
        {
            IEnumerator<ReaderSource>? inputs = null;
            Cursor? current = null;
            return new Cursor(Next, Dispose);

            async ValueTask<Input?> Next(bool useAsync, string reader, CancellationToken token)
            {
                inputs ??= sources.GetEnumerator();
                while (true)
                {
                    if (current is null)
                    {
                        if (!inputs.MoveNext())
                            return null;
                        var source = inputs.Current;
                        ArgumentNullException.ThrowIfNull(source);
                        current = source.Discover();
                    }

                    if (await current.Next(useAsync, reader, token).ConfigureAwait(false) is { } input)
                        return input;
                    current.Dispose();
                    current = null;
                }
            }

            void Dispose()
            {
                try { current?.Dispose(); }
                finally { inputs?.Dispose(); }
            }
        });
    }

    internal static ReaderSource FromAsyncFiles<TPartition>(
        Func<Func<CancellationToken, ValueTask<PartitionedFile<TPartition>?>>> discover,
        Func<string, CancellationToken, ValueTask<Stream>> open)
        => new(() =>
        {
            Func<CancellationToken, ValueTask<PartitionedFile<TPartition>?>>? next = null;
            return new Cursor(async (_, _, token) =>
            {
                next ??= discover();
                var file = await next(token).ConfigureAwait(false);
                return file is null ? null : new Input("object storage file", Path: file.Path,
                    Partition: file.Partition, OpenStream: cancellation => open(file.Path, cancellation), AsyncOnly: true);
            });
        }, asyncDiscovery: true);

    private static ReaderSource Sequence<T>(IEnumerable<T> items, Func<T, Input> describe, bool asyncOnly = false)
    {
        ArgumentNullException.ThrowIfNull(items);
        return new(() =>
        {
            IEnumerator<T>? enumerator = null;
            return new Cursor((_, _, _) =>
            {
                enumerator ??= items.GetEnumerator();
                return new(enumerator.MoveNext() ? describe(enumerator.Current) : null);
            }, () => enumerator?.Dispose());
        }, asyncDiscovery: asyncOnly);
    }

    private static Input FileInput(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return new("file", Path: path, OpenStream: _ => new(new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.SequentialScan | FileOptions.Asynchronous)));
    }

    private static Input StreamInput(Stream stream, bool leaveOpen)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new("stream", OpenStream: _ => new(leaveOpen ? new BorrowedStream(stream) : stream));
    }

    private static Input FactoryInput(Func<Stream> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return new("stream factory", OpenStream: _ => new(open()));
    }

    private static Input AsyncFactoryInput(Func<CancellationToken, ValueTask<Stream>> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return new("async stream factory", OpenStream: open, AsyncOnly: true);
    }

    internal Cursor Discover()
    {
        if (_asyncDiscovery)
        {
            Cursor? cursor = null;
            return new Cursor((useAsync, reader, token) =>
            {
                if (!useAsync)
                    throw new ReaderSourceNotSupportedException(reader, "async file discovery", ReaderSourceRejection.RequiresAsync);
                cursor ??= _discover!();
                return cursor.Next(true, reader, token);
            }, () => cursor?.Dispose());
        }

        if (_single is null)
            return _discover!();
        var input = _single;
        return new Cursor((_, _, _) =>
        {
            var next = input;
            input = null;
            return new(next);
        });
    }

    internal Action? RejectSynchronousRead(string reader)
    {
        var kind = _asyncDiscovery ? "async input sequence" : _single is { AsyncOnly: true } input ? input.Kind : null;
        return kind is null ? null : () =>
            throw new ReaderSourceNotSupportedException(reader, kind, ReaderSourceRejection.RequiresAsync);
    }

    internal void Validate(string reader, bool allowsText, bool useAsync, bool single = false)
    {
        if (single && _single is null)
            throw new ReaderSourceNotSupportedException(reader, "input sequence", ReaderSourceRejection.RequiresSingleInput);
        if (!useAsync && _asyncDiscovery)
            throw new ReaderSourceNotSupportedException(reader, "async file discovery", ReaderSourceRejection.RequiresAsync);
        _single?.Validate(reader, allowsText, useAsync);
    }

    internal Input GetSingle(string reader, bool allowsText, bool useAsync)
    {
        Validate(reader, allowsText, useAsync, single: true);
        return _single!;
    }

    internal sealed class Cursor(
        Func<bool, string, CancellationToken, ValueTask<Input?>> next,
        Action? dispose = null) : IDisposable
    {
        private Action? _dispose = dispose;

        public ValueTask<Input?> Next(bool useAsync, string reader, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return next(useAsync, reader, token);
        }

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    internal sealed record Input(string Kind,
        Func<CancellationToken, ValueTask<Stream>>? OpenStream = null,
        Func<TextReader>? OpenText = null,
        bool LeaveTextOpen = false,
        bool AsyncOnly = false,
        string? Path = null,
        object? Partition = null)
    {
        public void Validate(string reader, bool allowsText, bool useAsync)
        {
            if (OpenText is not null && !allowsText)
                throw new ReaderSourceNotSupportedException(reader, Kind, ReaderSourceRejection.RequiresByteStream);
            if (AsyncOnly && !useAsync)
                throw new ReaderSourceNotSupportedException(reader, Kind, ReaderSourceRejection.RequiresAsync);
        }

        public async ValueTask<Stream> OpenBytes(string reader, bool useAsync, bool seekable, CancellationToken token)
        {
            Validate(reader, allowsText: false, useAsync);
            token.ThrowIfCancellationRequested();
            var stream = await OpenStream!(token).ConfigureAwait(false);
            if (stream is null)
                throw new ArgumentException("The input factory must return a readable stream.");
            try
            {
                token.ThrowIfCancellationRequested();
                if (!stream.CanRead)
                    throw new ArgumentException("The input factory must return a readable stream.");
                if (seekable && !stream.CanSeek)
                    throw new ReaderSourceNotSupportedException(reader, Kind, ReaderSourceRejection.RequiresSeekableStream);
                return stream;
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

    private sealed class BorrowedStream(Stream stream) : Stream
    {
        public override bool CanRead => stream.CanRead;
        public override bool CanSeek => stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => stream.Length;
        public override long Position { get => stream.Position; set => stream.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);
        public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => stream.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => stream.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => stream.ReadAsync(buffer, offset, count, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
