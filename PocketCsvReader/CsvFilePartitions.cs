using System.Buffers;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PocketCsvReader;

// The planner identifies boundaries only. Each partition still uses Utf8RecordSource
// for full parsing, validation, and all field access.
internal sealed class CsvFilePartitions
{
    private const int ScanBufferSize = 64 * 1024;
    private readonly long _length;
    private readonly int _degree;
    private readonly byte _delimiter;
    private readonly byte? _quote;
    private readonly bool _doubleQuote;
    private readonly bool _crlf;
    private readonly SearchValues<byte> _syntax;
    private readonly List<long> _bounds = new();
    private long _rowStart;
    private long _closedQuote = -2;
    private long _pendingCr = -2;
    private int _rowsToHeader;
    private bool _quoted;
    private byte _previous;

    private CsvFilePartitions(long length, int degree, DialectDescriptor dialect)
    {
        _length = length;
        _degree = degree;
        _rowsToHeader = dialect.Header ? dialect.HeaderRows.Max() : 0;
        _delimiter = (byte)dialect.Delimiter;
        _quote = (byte?)dialect.QuoteChar;
        _doubleQuote = dialect.DoubleQuote;
        _crlf = dialect.LineTerminator == "\r\n";
        var syntax = _crlf ? new List<byte> { (byte)'\r', (byte)'\n' } : [(byte)'\n'];
        if (_quote is { } quote)
            syntax.Add(quote);
        _syntax = SearchValues.Create(syntax.ToArray());
    }

    public static bool Supports(CsvProfile profile)
    {
        var dialect = profile.Dialect;
        return profile.Resource?.Compression is null or ""
            && (string.IsNullOrEmpty(profile.Resource?.Encoding) || string.Equals(profile.Resource.Encoding, Encoding.UTF8.WebName, StringComparison.OrdinalIgnoreCase))
            && !profile.TrackPosition && profile.RowNumber is null && profile.Skip == 0 && profile.Take is null
            && profile.Filters.Count == 0 && Utf8RecordSource.Supports(profile)
            && dialect.LineTerminator is "\r\n" or "\n"
            && dialect.Delimiter is not ('\r' or '\n') && dialect.QuoteChar is not ('\r' or '\n')
            && dialect.Delimiter != dialect.QuoteChar && dialect.EscapeChar is null
            && dialect.CommentChar is null && dialect.CommentRows is not { Length: > 0 }
            && !dialect.SkipInitialSpace
            && (!dialect.Header || dialect.HeaderRows is [> 0, ..]);
    }

    public static async ValueTask<List<long>?> FindAsync(SafeFileHandle file, DialectDescriptor dialect,
        int degree, bool useAsync, CancellationToken token)
    {
        long length = RandomAccess.GetLength(file);
        if (length == 0)
            return null;

        var buffer = ArrayPool<byte>.Shared.Rent(ScanBufferSize);
        try
        {
            // Fill the prefix before checking the BOM, even if an OS read is short.
            int count = 0;
            while (count < Math.Min(length, 4))
            {
                count += await ReadAsync(file, buffer.AsMemory(count, (int)Math.Min(length, ScanBufferSize) - count),
                    count, useAsync, token).ConfigureAwait(false);
            }
            int bom = Utf8PreambleLength(buffer.AsSpan(0, count));
            if (bom < 0)
                return null;

            var planner = new CsvFilePartitions(length, degree, dialect);
            planner._bounds.Add(bom);
            planner._rowStart = bom;
            if (!planner.Scan(buffer.AsSpan(bom, count - bom), bom))
                return null;

            long offset = count;
            while (offset < length && planner._bounds.Count < degree)
            {
                count = await ReadAsync(file, buffer.AsMemory(0, (int)Math.Min(length - offset, ScanBufferSize)),
                    offset, useAsync, token).ConfigureAwait(false);
                if (!planner.Scan(buffer.AsSpan(0, count), offset))
                    return null;
                offset += count;
            }

            planner._bounds.Add(length);
            return planner._bounds;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int Utf8PreambleLength(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(Encoding.UTF8.Preamble))
            return Encoding.UTF8.Preamble.Length;
        if (prefix.StartsWith(Encoding.Unicode.Preamble) || prefix.StartsWith(Encoding.BigEndianUnicode.Preamble)
            || prefix.StartsWith<byte>([0, 0, 254, 255]))
            return -1;
        return 0;
    }

    private static async ValueTask<int> ReadAsync(SafeFileHandle file, Memory<byte> buffer,
        long offset, bool useAsync, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int count = useAsync
            ? await RandomAccess.ReadAsync(file, buffer, offset, token).ConfigureAwait(false)
            : RandomAccess.Read(file, buffer.Span, offset);
        if (count == 0)
            throw new EndOfStreamException("The CSV file ended while discovering partitions.");
        return count;
    }

    private bool Scan(ReadOnlySpan<byte> input, long offset)
    {
        int start = 0;
        while (_bounds.Count < _degree)
        {
            int relative = input[start..].IndexOfAny(_syntax);
            if (relative < 0)
                break;

            int index = start + relative;
            start = index + 1;
            long position = offset + index;
            byte current = input[index];
            byte previous = index == 0 ? _previous : input[index - 1];

            // Decline a split if CRLF framing is ambiguous. The normal parser
            // will preserve its regular handling of the unusual terminator.
            if (_pendingCr >= 0 && (position != _pendingCr + 1 || current != (byte)'\n'))
                return false;

            if (current == _quote)
            {
                if (_quoted)
                {
                    _quoted = false;
                    _closedQuote = position;
                }
                else if (position == _rowStart || previous == _delimiter || (_doubleQuote && position == _closedQuote + 1))
                {
                    _quoted = true;
                }
            }
            else if (!_quoted)
            {
                if (current == (byte)'\r')
                {
                    _pendingCr = position;
                }
                else if (!_crlf || _pendingCr >= 0)
                {
                    _pendingCr = -2;
                    _rowStart = position + 1;
                    if (_rowsToHeader > 0)
                        _rowsToHeader--;
                    else if (_rowStart >= (_length / _degree) * _bounds.Count && _rowStart < _length)
                        _bounds.Add(_rowStart);
                }
            }
        }

        if (_pendingCr >= 0 && _pendingCr != offset + input.Length - 1)
            return false;
        if (!input.IsEmpty)
            _previous = input[^1];
        return true;
    }
}

internal sealed class CsvPartitionStream(SafeFileHandle file, long start, long end) : Stream
{
    private long _position = start;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int size = Limit(buffer.Length);
        return size == 0 ? 0 : Advance(RandomAccess.Read(file, buffer[..size], _position));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int size = Limit(buffer.Length);
        return size == 0 ? 0 : Advance(await RandomAccess.ReadAsync(file, buffer[..size], _position, cancellationToken).ConfigureAwait(false));
    }

    private int Limit(int count) => (int)Math.Min(count, end - _position);

    private int Advance(int count)
    {
        if (count == 0)
            throw new EndOfStreamException("The CSV file ended inside a partition.");
        _position += count;
        return count;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
