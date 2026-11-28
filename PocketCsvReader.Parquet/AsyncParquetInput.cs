using System.Buffers;

namespace PocketCsvReader.Parquet;

// ParquetSharp calls synchronous Stream.Read callbacks. The caller runs native operations
// on a worker so this adapter can wait for actual asynchronous input reads.
internal sealed class AsyncParquetInput(Stream input) : Stream
{
    private const int BufferSize = 64 * 1024;

    public CancellationToken CancellationToken { get; set; }
    public override bool CanRead => input.CanRead;
    public override bool CanSeek => input.CanSeek;
    public override bool CanWrite => false;
    public override long Length => input.Length;
    public override long Position
    {
        get => input.Position;
        set => input.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadInput(buffer.AsMemory(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            return 0;

        var length = Math.Min(buffer.Length, BufferSize);
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var read = ReadInput(rented.AsMemory(0, length));
            rented.AsSpan(0, read).CopyTo(buffer);
            return read;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => input.Seek(offset, origin);

    public override void Flush() => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int ReadInput(Memory<byte> buffer)
    {
        CancellationToken.ThrowIfCancellationRequested();
        var read = input.ReadAsync(buffer, CancellationToken);
        return read.IsCompletedSuccessfully ? read.Result : read.AsTask().GetAwaiter().GetResult();
    }
}
