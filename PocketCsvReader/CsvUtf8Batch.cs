using System.Buffers;

namespace PocketCsvReader;

// The source and each handed-off group hold one reference to the original bytes.
// Everyone reads those bytes until the source needs to fill a new input buffer.
internal sealed class CsvInputLease(byte[] bytes)
{
    private int _references = 1;

    public byte[] Bytes { get; } = bytes;

    public void AddReference() => Interlocked.Increment(ref _references);

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
            ArrayPool<byte>.Shared.Return(Bytes);
    }
}

internal readonly record struct CsvIndexedRows(
    int[] FieldEnds, int[] RowEnds, int Start, int End, int ByteLength, int TerminatorLength)
{
    public int Count => End - Start;
}

internal sealed class CsvUtf8Batch : IDisposable
{
    private readonly CsvInputLease _input;
    private readonly CsvIndexedRows _rows;
    private int _position;
    private int _row;
    private int _firstField;

    public CsvUtf8Batch(CsvInputLease input, CsvIndexedRows rows, int position)
    {
        _input = input;
        _rows = rows;
        _position = position;
        _row = rows.Start;
        _firstField = _row == 0 ? 0 : rows.RowEnds[_row - 1];
        input.AddReference();
    }

    public int Count => _rows.Count;
    // Count the indexed payload and metadata toward the mapper batch size.
    public long IndexedBytes => _rows.ByteLength + ((long)sizeof(int) * (_rows.RowEnds[_rows.End - 1] + Count));

    public CurrentRecord Advance(Utf8FieldBuffer decoder)
    {
        int firstField = _firstField;
        int lastField = _rows.RowEnds[_row++];
        int length = (_rows.FieldEnds[lastField - 1] & CsvFieldOffset.OffsetMask) + _rows.TerminatorLength;
        int fieldCount = lastField - firstField;
        decoder.Reset(length, fieldCount);
        var record = new CurrentRecord(_input.Bytes.AsMemory(_position, length),
            _rows.FieldEnds, firstField, fieldCount, decoder);
        _position += length;
        _firstField = lastField;
        return record;
    }

    public void Dispose()
    {
        ArrayPool<int>.Shared.Return(_rows.FieldEnds);
        ArrayPool<int>.Shared.Return(_rows.RowEnds);
        _input.Release();
    }
}
