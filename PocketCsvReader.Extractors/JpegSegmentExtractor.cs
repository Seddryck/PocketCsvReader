using System.Buffers.Binary;

namespace PocketCsvReader.Extractors;

/// <summary>Exposes the payload of a JPEG marker segment before the first start-of-scan marker.</summary>
/// <remarks>Supports seekable and forward-only input. Occurrences are one-based among matching segments.</remarks>
public sealed class JpegSegmentExtractor : IExtractor
{
    private readonly byte _marker;
    private readonly byte[] _identifier;
    private readonly int _occurrence;
    private readonly bool _stripIdentifier;

    public JpegSegmentExtractor(byte marker, ReadOnlySpan<byte> identifier = default, int occurrence = 1,
        bool stripIdentifier = false)
    {
        if (marker is < 0xC0 or (>= 0xD0 and <= 0xDA) or 0xFF)
            throw new ArgumentOutOfRangeException(nameof(marker), "Select a length-bearing JPEG marker before SOS.");
        if (identifier.Length > ushort.MaxValue - 2)
            throw new ArgumentOutOfRangeException(nameof(identifier));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(occurrence);
        (_marker, _identifier, _occurrence, _stripIdentifier) = (marker, identifier.ToArray(), occurrence, stripIdentifier);
    }

    public Stream Extract(Stream source)
    {
        ExtractionInput.Validate(source);
        Span<byte> bytes = stackalloc byte[2];
        ExtractionInput.ReadExactly(source, bytes);
        if (BinaryPrimitives.ReadUInt16BigEndian(bytes) != 0xFFD8)
            throw new InvalidDataException("The JPEG start-of-image marker is missing.");

        int remaining = _occurrence;
        var identifier = new byte[_identifier.Length];
        while (ReadSegmentMarker(source) is int marker)
        {
            ExtractionInput.ReadExactly(source, bytes);
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes) - 2;
            ExtractionInput.RequireAvailable(source, length);
            if (marker != _marker || length < identifier.Length)
            {
                ExtractionInput.Skip(source, length);
                continue;
            }

            ExtractionInput.ReadExactly(source, identifier);
            int rest = length - identifier.Length;
            if (!identifier.AsSpan().SequenceEqual(_identifier) || --remaining != 0)
            {
                ExtractionInput.Skip(source, rest);
                continue;
            }
            return OpenPayload(source, identifier, rest);
        }
        throw new InvalidDataException($"JPEG marker 0x{_marker:X2} occurrence {_occurrence} was not found.");
    }

    private static int? ReadSegmentMarker(Stream source)
    {
        while (true)
        {
            if (ExtractionInput.ReadByte(source) != 0xFF)
                throw new InvalidDataException("Expected a JPEG marker.");
            int marker;
            do { marker = ExtractionInput.ReadByte(source); } while (marker == 0xFF);
            if (marker is 0xD9 or 0xDA) return null;
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) continue;
            if (marker < 0xC0 || marker == 0xD8)
                throw new InvalidDataException("Invalid JPEG marker before scan data.");
            return marker;
        }
    }

    private Stream OpenPayload(Stream source, byte[] identifier, int remainingBytes)
    {
        if (_stripIdentifier || identifier.Length == 0)
            return new PayloadStream(source, remainingBytes);
        if (source.CanSeek)
        {
            source.Seek(-identifier.Length, SeekOrigin.Current);
            return new PayloadStream(source, remainingBytes + identifier.Length);
        }

        // Replay only the inspected identifier on forward-only input.
        var prefix = new MemoryStream(identifier, writable: false);
        return new PrefixedPayloadStream(prefix, new PayloadStream(source, remainingBytes));
    }

    private sealed class PrefixedPayloadStream(Stream prefix, Stream payload) : Stream
    {
        public override bool CanRead => payload.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => prefix.Length + payload.Length;
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int read = prefix.Read(buffer);
            return read == 0 ? payload.Read(buffer) : read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = prefix.Read(buffer.Span);
            return read == 0 ? payload.ReadAsync(buffer, cancellationToken) : ValueTask.FromResult(read);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                prefix.Dispose();
                payload.Dispose();
            }
            base.Dispose(disposing);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
