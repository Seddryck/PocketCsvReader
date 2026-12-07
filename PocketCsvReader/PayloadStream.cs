namespace PocketCsvReader;

// A read-only view with its own logical origin. A forward-only view consumes only
// the declared range and reports a short source as a truncated payload.
internal sealed class PayloadStream : Stream
{
    private readonly Stream _source;
    private readonly long _origin;
    private readonly long _length;
    private readonly bool _ownsStream;
    private readonly IDisposable? _owner;
    private readonly bool _seekable;
    private long _position;
    private bool _disposed;

    public PayloadStream(Stream source, long length, bool ownsStream = false, IDisposable? owner = null)
    {
        _source = source;
        _length = length;
        _ownsStream = ownsStream;
        _owner = owner;
        _seekable = source.CanSeek;
        if (_seekable)
        {
            _origin = source.Position;
            if (length < 0 || length > source.Length - _origin)
                throw new InvalidDataException("The declared range exceeds the available input.");
        }
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed && _seekable;
    public override bool CanWrite => false;
    public override long Length { get { CheckOpen(); return _length; } }
    public override long Position { get { CheckOpen(); return _position; } set => Seek(value, SeekOrigin.Begin); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int count = PrepareRead(buffer.Length);
        return count == 0 ? 0 : Advance(_source.Read(buffer[..count]));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int count = PrepareRead(buffer.Length);
        return count == 0 ? 0 : Advance(await _source.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false));
    }

    private int PrepareRead(int count)
    {
        CheckOpen();
        int available = (int)Math.Min(count, _length - _position);
        if (available != 0 && _seekable && _source.Position != _origin + _position)
            _source.Position = _origin + _position;
        return available;
    }

    private int Advance(int count)
    {
        if (count == 0)
            throw new InvalidDataException("The selected payload is truncated.");
        _position += count;
        return count;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        CheckOpen();
        if (!_seekable) throw new NotSupportedException("The payload is forward-only.");
        long basis = origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => _position,
            SeekOrigin.End => _length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (offset < -basis || offset > _length - basis)
            throw new IOException("Cannot seek outside the payload.");
        return _position = basis + offset;
    }

    private void CheckOpen() => ObjectDisposedException.ThrowIf(_disposed, this);

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try
            {
                if (_ownsStream) _source.Dispose();
            }
            finally { _owner?.Dispose(); }
        }
        base.Dispose(disposing);
    }

    public override void Flush() => CheckOpen();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
