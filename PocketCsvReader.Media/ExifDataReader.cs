using System.Data;

namespace PocketCsvReader.Media;

internal sealed class ExifDataReader(
    IEnumerable<Func<Stream>>? sources,
    IExtractor[] stages,
    ExifColumn[] columns,
    Dictionary<string, int> ordinals,
    ReaderSource? readerSource = null) : IAsyncDataReader, IReaderSourceInfo
{
    private readonly object[] _values = new object[columns.Length];
    private readonly Action? _rejectSyncRead = readerSource?.RejectSynchronousRead(nameof(ExifReader));
    private IEnumerator<Func<Stream>>? _inputs;
    private ReaderSource.Cursor? _sourceInputs;
    private ReaderSource.Input? _pendingInput;

    public ReaderSourceInfo? CurrentInput { get; private set; }
    private bool _end;
    private bool _pending;
    private bool _hasCurrent;
    private int _busy;

    public int Depth => 0;
    public bool IsClosed { get; private set; }
    public int RecordsAffected => -1;
    public int FieldCount => columns.Length;
    public object this[int ordinal] => GetValue(ordinal);
    public object this[string name] => GetValue(GetOrdinal(name));

    public bool Read()
    {
        EnterOperation();
        try
        {
            _rejectSyncRead?.Invoke();
            using (var source = OpenNext(false, default).GetAwaiter().GetResult())
            {
                if (source is null) return false;
                ReadMetadata(source);
            }
            return _hasCurrent = true;
        }
        finally { ExitOperation(); }
    }

    public async Task<bool> ReadAsync(CancellationToken cancellationToken = default)
    {
        EnterOperation();
        try
        {
            var source = await OpenNext(true, cancellationToken).ConfigureAwait(false);
            if (source is null) return false;
            await using (source.ConfigureAwait(false))
                ReadMetadata(source);
            cancellationToken.ThrowIfCancellationRequested();
            return _hasCurrent = true;
        }
        finally { ExitOperation(); }
    }

    private async ValueTask<Stream?> OpenNext(bool useAsync, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        cancellationToken.ThrowIfCancellationRequested();
        _hasCurrent = false;
        CurrentInput = null;
        Array.Clear(_values);
        if (_end) return null;

        if (readerSource is not null)
        {
            _sourceInputs ??= readerSource.Discover();
            _pendingInput ??= await _sourceInputs.Next(useAsync, nameof(ExifReader), cancellationToken).ConfigureAwait(false);
            if (_pendingInput is not { } input)
            {
                FinishInputs();
                return null;
            }
            // Discovery can trigger cancellation. Retry this input before advancing the cursor.
            cancellationToken.ThrowIfCancellationRequested();
            _pendingInput = null;
            var stream = await input.OpenBytes(nameof(ExifReader), useAsync, seekable: false, cancellationToken)
                .ConfigureAwait(false);
            CurrentInput = new(input.Path, input.Partition);
            return stream;
        }

        _inputs ??= sources!.GetEnumerator();
        if (!_pending && !_inputs.MoveNext())
        {
            FinishInputs();
            return null;
        }

        _pending = true;
        cancellationToken.ThrowIfCancellationRequested();
        _pending = false;
        return _inputs.Current?.Invoke() ?? throw new InvalidOperationException("An EXIF source factory must return a stream.");
    }

    private void ReadMetadata(Stream source)
    {
        var directories = ExifReader.ReadDirectories(source, stages);
        for (int i = 0; i < columns.Length; i++)
            _values[i] = columns[i].Read(directories);
    }

    public string GetName(int ordinal) => Column(ordinal).Name;
    public int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return ordinals.TryGetValue(name, out int ordinal) ? ordinal : throw new IndexOutOfRangeException(name);
    }
    public Type GetFieldType(int ordinal) => Column(ordinal).FieldType;
    public string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
    public object GetValue(int ordinal)
    {
        EnsureCurrent();
        _ = Column(ordinal);
        return _values[ordinal];
    }

    public int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        EnsureCurrent();
        int count = Math.Min(values.Length, FieldCount);
        Array.Copy(_values, values, count);
        return count;
    }

    public bool IsDBNull(int ordinal) => GetValue(ordinal) == DBNull.Value;
    public bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
    public byte GetByte(int ordinal) => (byte)GetValue(ordinal);
    public char GetChar(int ordinal) => (char)GetValue(ordinal);
    public DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
    public decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
    public double GetDouble(int ordinal) => (double)GetValue(ordinal);
    public float GetFloat(int ordinal) => (float)GetValue(ordinal);
    public Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
    public short GetInt16(int ordinal) => (short)GetValue(ordinal);
    public int GetInt32(int ordinal) => (int)GetValue(ordinal);
    public long GetInt64(int ordinal) => (long)GetValue(ordinal);
    public string GetString(int ordinal) => (string)GetValue(ordinal);
    public long GetBytes(int ordinal, long fieldOffset, byte[]? buffer, int bufferOffset, int length)
        => CopyField<byte>((byte[])GetValue(ordinal), fieldOffset, buffer, bufferOffset, length);
    public long GetChars(int ordinal, long fieldOffset, char[]? buffer, int bufferOffset, int length)
        => CopyField(GetString(ordinal).AsSpan(), fieldOffset, buffer, bufferOffset, length);

    public IDataReader GetData(int ordinal) => throw new NotSupportedException("EXIF fields cannot contain nested data readers.");
    public DataTable? GetSchemaTable() => null;
    public bool NextResult() => false;

    private ExifColumn Column(int ordinal) => (uint)ordinal < (uint)columns.Length
        ? columns[ordinal]
        : throw new IndexOutOfRangeException($"EXIF column ordinal {ordinal} is out of range.");

    private void EnsureCurrent()
    {
        ObjectDisposedException.ThrowIf(IsClosed, this);
        if (!_hasCurrent)
            throw new InvalidOperationException("There is no current EXIF record.");
    }

    private static long CopyField<T>(ReadOnlySpan<T> field, long fieldOffset, T[]? buffer, int bufferOffset, int length)
    {
        if (buffer is null) return field.Length;
        ArgumentOutOfRangeException.ThrowIfNegative(fieldOffset);
        var target = buffer.AsSpan(bufferOffset, length);
        if (fieldOffset >= field.Length) return 0;
        var available = field[(int)fieldOffset..];
        int count = Math.Min(available.Length, target.Length);
        available[..count].CopyTo(target);
        return count;
    }

    private void FinishInputs()
    {
        var inputs = _inputs;
        _inputs = null;
        _end = true;
        var sourceInputs = _sourceInputs;
        _sourceInputs = null;
        _pendingInput = null;
        try { inputs?.Dispose(); }
        finally { sourceInputs?.Dispose(); }
    }

    public void Close()
    {
        EnterOperation();
        try
        {
            if (IsClosed) return;
            IsClosed = true;
            _hasCurrent = false;
            CurrentInput = null;
            Array.Clear(_values);
            FinishInputs();
        }
        finally { ExitOperation(); }
    }

    public void Dispose() => Close();

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }

    private void EnterOperation()
    {
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            throw new InvalidOperationException("Concurrent EXIF reader operations are not supported.");
    }

    private void ExitOperation() => Volatile.Write(ref _busy, 0);
}
