using System.Text;

namespace PocketCsvReader.Csvy;

// The same decoded input and unread section of the header buffer are handed to the CSV parser.
internal sealed class FrontMatterInput(TextReader input, bool leaveOpen = false) : TextReader
{
    private readonly char[] _buffer = new char[4096];
    private int _position;
    private int _length;

    private async ValueTask<bool> EnsureAvailable(bool asynchronous, CancellationToken token)
    {
        if (_position < _length)
            return true;
        _position = 0;
        _length = asynchronous ? await input.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false)
            : input.Read(_buffer.AsSpan());
        return _length > 0;
    }

    internal async ValueTask<(string? Line, string? Terminator)> ReadHeaderLine(bool asynchronous, CancellationToken token)
    {
        StringBuilder? partial = null;
        while (await EnsureAvailable(asynchronous, token).ConfigureAwait(false))
        {
            int ending = _buffer.AsSpan(_position, _length - _position).IndexOfAny('\r', '\n');
            int length = ending < 0 ? _length - _position : ending;
            if (ending < 0)
            {
                (partial ??= new StringBuilder()).Append(_buffer.AsSpan(_position, length));
                _position += length;
                continue;
            }

            string line = CompleteLine(partial, _buffer.AsSpan(_position, length));
            _position += length;
            char character = _buffer[_position++];
            if (character == '\r' && await EnsureAvailable(asynchronous, token).ConfigureAwait(false) && _buffer[_position] == '\n')
            {
                _position++;
                return (line, "\r\n");
            }
            return (line, character == '\r' ? "\r" : "\n");
        }
        return (partial is null ? null : CompleteLine(partial, []), null);
    }

    private static string CompleteLine(StringBuilder? partial, ReadOnlySpan<char> tail)
    {
        if (partial is null)
            return new string(tail);
        partial.Append(tail);
        return partial.ToString();
    }

    internal async ValueTask SkipEmptyLines(bool asynchronous, CancellationToken token)
    {
        while (await EnsureAvailable(asynchronous, token).ConfigureAwait(false))
        {
            int next = _buffer.AsSpan(_position, _length - _position).IndexOfAnyExcept('\r', '\n');
            if (next >= 0)
            {
                _position += next;
                return;
            }
            _position = _length;
        }
    }

    public override int Read(Span<char> buffer)
        => _position < _length ? CopyBuffered(buffer) : input.Read(buffer);

    public override int Read(char[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));

    public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _position < _length ? new(CopyBuffered(buffer.Span)) : input.ReadAsync(buffer, cancellationToken);
    }

    private int CopyBuffered(Span<char> destination)
    {
        int count = Math.Min(destination.Length, _length - _position);
        _buffer.AsSpan(_position, count).CopyTo(destination);
        _position += count;
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !leaveOpen)
            input.Dispose();
        base.Dispose(disposing);
    }
}
