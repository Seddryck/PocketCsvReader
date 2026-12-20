using Apache.Arrow;
using Apache.Arrow.C;
using Apache.Arrow.Ipc;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PocketCsvReader.Avro;

internal sealed partial class AvroArrowStream(
    IArrowArrayStream batches, AvroArrowStream.Input input, SafeHandle context, bool leaveOpen, AvroWriterSchema writerSchema)
    : IAvroSchemaStream
{
    private readonly object _gate = new();
    private bool _disposed;
    private bool _failed;

    public Schema Schema => batches.Schema;
    public AvroWriterSchema WriterSchema { get; } = writerSchema;

    public static AvroArrowStream Open(Stream stream, int batchSize, bool leaveOpen, bool asynchronous,
        CancellationToken cancellationToken = default)
    {
        var input = new Input(stream, asynchronous) { Token = cancellationToken };
        InputContext? context = null;
        IArrowArrayStream? batches = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("PocketCsvReader.Avro requires a Windows x64 process.");

            context = new InputContext(input);
            batches = Import(input, context, batchSize);
            input.ThrowIfFailed();
            cancellationToken.ThrowIfCancellationRequested();
            input.Token = default;
            return new AvroArrowStream(batches, input, context, leaveOpen, input.FinishHeader());
        }
        catch
        {
            Release(batches, input, context, leaveOpen);
            throw;
        }
    }

    public ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
        => input.Asynchronous
            ? new(Task.Run(() => ReadBatch(cancellationToken), cancellationToken))
            : new(ReadBatch(cancellationToken));

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            Release(batches, input, context, leaveOpen);
        }
    }

    private RecordBatch? ReadBatch(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (_failed)
                throw new InvalidOperationException("The Avro Arrow stream cannot continue after a failed read.");

            input.Token = cancellationToken;
            RecordBatch? batch = null;
            try
            {
                batch = batches.ReadNextRecordBatchAsync(cancellationToken).GetAwaiter().GetResult();
                input.ThrowIfFailed();
                cancellationToken.ThrowIfCancellationRequested();
                return batch;
            }
            catch (Exception exception)
            {
                _failed = true;
                batch?.Dispose();
                input.ThrowIfFailed();
                cancellationToken.ThrowIfCancellationRequested();
                // Arrow .NET reports a failed get_next callback as a plain Exception.
                if (exception.GetType() == typeof(Exception))
                    throw new InvalidDataException(exception.Message, exception);
                throw;
            }
            finally
            {
                input.Token = default;
                GC.KeepAlive(context);
            }
        }
    }

    // The Arrow C stream and its native input callback require pointer types.
#pragma warning disable S6640
    private static unsafe IArrowArrayStream Import(Input input, SafeHandle context, int batchSize)
    {
        const int errorCapacity = 1024;
        var nativeStream = CArrowArrayStream.Create();
        try
        {
            byte* error = stackalloc byte[errorCapacity];
            nuint errorSize = OpenNative(&ReadInput, context, (nuint)batchSize, nativeStream,
                error, errorCapacity);
            if (errorSize == 0)
                return CArrowArrayStreamImporter.ImportArrayStream(nativeStream);

            input.ThrowIfFailed();
            throw new InvalidDataException(Encoding.UTF8.GetString(error, (int)errorSize));
        }
        finally
        {
            CArrowArrayStream.Free(nativeStream);
        }
    }

    private static void Release(IArrowArrayStream? batches, Input input, SafeHandle? context, bool leaveOpen)
    {
        try
        {
            batches?.Dispose();
        }
        finally
        {
            context?.Dispose();
            input.Release(leaveOpen);
        }
    }

    [LibraryImport("pocketcsvreader_avro", EntryPoint = "pocketcsvreader_avro_open")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe partial nuint OpenNative(
        delegate* unmanaged[Cdecl]<nint, byte*, nuint, nint> read, SafeHandle context, nuint batchSize,
        CArrowArrayStream* stream, byte* error, nuint errorCapacity);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe nint ReadInput(nint context, byte* destination, nuint count)
    {
        var input = (Input)GCHandle.FromIntPtr(context).Target!;
        try
        {
            return input.Read(new Span<byte>(destination, (int)Math.Min(count, Input.ReadSize)));
        }
        catch (Exception exception)
        {
            input.Failure ??= ExceptionDispatchInfo.Capture(exception);
            return -1;
        }
    }

#pragma warning restore S6640

    private sealed class InputContext : SafeHandle
    {
        public InputContext(Input input)
            : base(IntPtr.Zero, ownsHandle: true)
            => SetHandle(GCHandle.ToIntPtr(GCHandle.Alloc(input)));

        public override bool IsInvalid => handle == IntPtr.Zero;

        protected override bool ReleaseHandle()
        {
            GCHandle.FromIntPtr(handle).Free();
            return true;
        }
    }

    internal sealed class Input(Stream stream, bool asynchronous)
    {
        public const int ReadSize = 64 * 1024;

        private byte[]? _buffer;
        private MemoryStream? _header = new();

        public AvroWriterSchema FinishHeader()
        {
            using var header = _header ?? throw new InvalidOperationException("The Avro header has already been read.");
            _header = null;
            return AvroWriterSchema.ReadHeader(header);
        }

        public CancellationToken Token { get; set; }

        public ExceptionDispatchInfo? Failure { get; set; }

        public bool Asynchronous => asynchronous;

        public int Read(Span<byte> destination)
        {
            Token.ThrowIfCancellationRequested();
            if (_header is not null && destination.Length > 1024)
                destination = destination[..1024];
            if (!asynchronous)
                {
                int read = stream.Read(destination);
                _header?.Write(destination[..read]);
                return read;
            }

            // The callback runs on a worker. Only the actual input I/O is asynchronous.
            _buffer ??= ArrayPool<byte>.Shared.Rent(ReadSize);
            int count = ReadStreamAsync(_buffer.AsMemory(0, destination.Length)).GetAwaiter().GetResult();
            _buffer.AsSpan(0, count).CopyTo(destination);
            _header?.Write(destination[..count]);
            return count;
        }

        public void ThrowIfFailed() => Failure?.Throw();

        public void Release(bool leaveOpen)
        {
            _header?.Dispose();
            if (_buffer is not null)
                ArrayPool<byte>.Shared.Return(_buffer);
            if (!leaveOpen)
                stream.Dispose();
        }

        private async Task<int> ReadStreamAsync(Memory<byte> destination)
            => await stream.ReadAsync(destination, Token).ConfigureAwait(false);
    }
}
