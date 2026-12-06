namespace PocketCsvReader;

// Retains the exact bytes fetched by the parser, including bytes read ahead of the last sampled record.
internal sealed class SampleReplayStream(Stream source, bool leaveOpen, bool capture = true, long? maximumBytes = null) : Stream
{
    private MemoryStream? _prefix = capture ? new() : null;
    private bool _sampling = true;
    private long _sampleBytesRead;
    private bool _disposed;

    public void BeginReplay()
    {
        _sampling = false;
        _prefix!.Position = 0;
    }

    public override bool CanRead => !_disposed && source.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sampling)
        {
            var replayed = ReadPrefix(buffer);
            return replayed != 0 ? replayed : source.Read(buffer);
        }
        if (buffer.IsEmpty) return 0;
        if (maximumBytes is long limit)
        {
            var remaining = limit - _sampleBytesRead;
            if (remaining == 0)
                throw new InvalidDataException($"Schema sampling reached the configured {maximumBytes}-byte limit.");
            buffer = buffer[..(int)Math.Min(buffer.Length, remaining)];
        }

        var read = source.Read(buffer);
        _sampleBytesRead += read;
        _prefix?.Write(buffer[..read]);
        return read;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_sampling) return base.ReadAsync(buffer, cancellationToken);
        var replayed = ReadPrefix(buffer.Span);
        return replayed != 0 ? ValueTask.FromResult(replayed) : source.ReadAsync(buffer, cancellationToken);
    }

    private int ReadPrefix(Span<byte> buffer)
    {
        if (_prefix is null) return 0;
        var read = _prefix.Read(buffer);
        if (_prefix.Position == _prefix.Length)
        {
            _prefix.Dispose();
            _prefix = null;
        }
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _prefix?.Dispose();
            _prefix = null;
            if (!leaveOpen) source.Dispose();
        }
        base.Dispose(disposing);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
