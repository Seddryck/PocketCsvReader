using System.Buffers;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PocketCsvReader;

// The planner identifies boundaries only. Each partition still uses Utf8RecordSource
// for full parsing, validation, and all field access.
internal sealed class CsvFilePartitions
{
    private const int ScanBufferSize = 64 * 1024;
    private const int ProbeBufferSize = 4 * 1024;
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
        return SupportsInput(profile) && SupportsFraming(dialect) && SupportsRows(dialect);
    }

    private static bool SupportsInput(CsvProfile profile)
        => profile.Extractors.Count == 0 && profile.Resource?.Compression is null or ""
            && (string.IsNullOrEmpty(profile.Resource?.Encoding)
                || string.Equals(profile.Resource.Encoding, Encoding.UTF8.WebName, StringComparison.OrdinalIgnoreCase))
            && !profile.TrackPosition && profile.RowNumber is null && profile.Skip == 0 && profile.Take is null
            && profile.Filters.Count == 0 && Utf8RecordSource.Supports(profile);

    private static bool SupportsFraming(DialectDescriptor dialect)
        => dialect.LineTerminator is "\r\n" or "\n"
            && dialect.Delimiter is not ('\r' or '\n') && dialect.QuoteChar is not ('\r' or '\n')
            && dialect.Delimiter != dialect.QuoteChar && dialect.EscapeChar is null;

    private static bool SupportsRows(DialectDescriptor dialect)
        => dialect.CommentChar is null && dialect.CommentRows is not { Length: > 0 }
            && !dialect.SkipInitialSpace
            && (!dialect.Header || dialect.HeaderRows is [> 0, ..]);

    public static async ValueTask<List<long>?> FindAsync(SafeFileHandle file, DialectDescriptor dialect,
        int degree, bool useAsync, CancellationToken token)
    {
        long length = RandomAccess.GetLength(file);
        if (length == 0)
            return null;

        bool useLocalProbes = dialect.QuoteChar is null && (!dialect.Header || dialect.HeaderRows is [1]);
        int initialSize = useLocalProbes ? 4 : ScanBufferSize;
        var buffer = ArrayPool<byte>.Shared.Rent(initialSize);
        try
        {
            // Fill the prefix before checking the BOM, even if an OS read is short.
            int count = 0;
            while (count < Math.Min(length, 4))
            {
                count += await ReadAsync(file, buffer.AsMemory(count, (int)Math.Min(length, initialSize) - count),
                    count, useAsync, token).ConfigureAwait(false);
            }
            int bom = Utf8PreambleLength(buffer.AsSpan(0, count));
            if (bom < 0)
                return null;

            if (useLocalProbes)
            {
                return await FindUnquotedAsync(file, bom, length, degree, dialect.LineTerminator == "\r\n",
                    useAsync, token).ConfigureAwait(false);
            }

            var planner = new CsvFilePartitions(length, degree, dialect);
            return await planner.FindQuotedAsync(file, buffer, bom, count, useAsync, token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask<List<long>?> FindQuotedAsync(SafeFileHandle file, byte[] buffer, int bom,
        int count, bool useAsync, CancellationToken token)
    {
        _bounds.Add(bom);
        _rowStart = bom;
        if (!Scan(buffer.AsSpan(bom, count - bom), bom))
            return null;

        long offset = count;
        while (offset < _length && _bounds.Count < _degree)
        {
            count = await ReadAsync(file, buffer.AsMemory(0, (int)Math.Min(_length - offset, ScanBufferSize)),
                offset, useAsync, token).ConfigureAwait(false);
            if (!Scan(buffer.AsSpan(0, count), offset))
                return null;
            offset += count;
        }

        _bounds.Add(_length);
        return _bounds;
    }

    private static async ValueTask<List<long>?> FindUnquotedAsync(SafeFileHandle file, long start, long end,
        int degree, bool crlf, bool useAsync, CancellationToken token)
    {
        int count = (int)Math.Min(degree, end - start);
        if (count < 2)
            return null;

        long size = (end - start) / count;
        var splits = new long[count - 1];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = count - 1, CancellationToken = token };
        await Parallel.ForAsync(1, count, parallel, async (index, cancellation) =>
        {
            long nominal = start + (size * index);
            long limit = index == count - 1 ? end : nominal + size;
            splits[index - 1] = await ProbeUnquotedAsync(file, nominal, limit, crlf, useAsync, cancellation)
                .ConfigureAwait(false);
        }).ConfigureAwait(false);

        var bounds = new List<long> { start };
        foreach (long split in splits)
        {
            // A long record can cover an entire nominal range. Omit an
            // unavailable split and coalesce probes that hit the same delimiter.
            if (split > bounds[^1] && split < end)
                bounds.Add(split);
        }

        bounds.Add(end);
        return bounds;
    }

    private static async ValueTask<long> ProbeUnquotedAsync(SafeFileHandle file, long nominal, long limit,
        bool crlf, bool useAsync, CancellationToken token)
    {
        // Include a full terminator before the nominal cut so a cut on either half of a
        // CRLF, or immediately after LF, cannot drop a complete record.
        long offset = Math.Max(0, nominal - (crlf ? 2 : 1));
        byte previous = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(ProbeBufferSize);
        try
        {
            while (offset < limit)
            {
                int count = await ReadAsync(file, buffer.AsMemory(0, (int)Math.Min(limit - offset, ProbeBufferSize)),
                    offset, useAsync, token).ConfigureAwait(false);
                int terminator = FindTerminator(buffer.AsSpan(0, count), previous, crlf);
                if (terminator >= 0)
                    return offset + terminator + 1;
                previous = buffer[count - 1];
                offset += count;
            }

            return 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int FindTerminator(ReadOnlySpan<byte> input, byte previous, bool crlf)
    {
        if (!crlf)
            return input.IndexOf((byte)'\n');

        if (previous == (byte)'\r' && input[0] == (byte)'\n')
            return 0;
        int relative = input.IndexOf("\r\n"u8);
        return relative < 0 ? -1 : relative + 1;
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
                ScanQuote(position, previous);
            else if (!_quoted)
                ScanTerminator(position, current);
        }

        if (_pendingCr >= 0 && _pendingCr != offset + input.Length - 1)
            return false;
        if (!input.IsEmpty)
            _previous = input[^1];
        return true;
    }
    private void ScanQuote(long position, byte previous)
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

    private void ScanTerminator(long position, byte current)
    {
        if (current == (byte)'\r')
        {
            _pendingCr = position;
            return;
        }
        if (_crlf && _pendingCr < 0)
            return;

        _pendingCr = -2;
        _rowStart = position + 1;
        if (_rowsToHeader > 0)
            _rowsToHeader--;
        else if (_rowStart >= (_length / _degree) * _bounds.Count && _rowStart < _length)
            _bounds.Add(_rowStart);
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
