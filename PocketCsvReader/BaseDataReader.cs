using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Threading.Tasks;
using System.Globalization;
using PocketCsvReader.Configuration;
using System.Reflection;
using System.Xml.Linq;
using PocketCsvReader.FieldParsing;
using PocketCsvReader.Compression;

namespace PocketCsvReader;
public abstract partial class BaseDataReader<TProfile> : BaseDataRecord<TProfile>, IAsyncDataReader
    where TProfile : IProfile
{
    private bool _isClosed = false;
    private bool _initialized;
    private bool _hasCurrentRecord;
    private protected bool HasActiveRecord => _hasCurrentRecord && !_isClosed && !_disposed;
    /// <summary>The current record start, or null when tracking is disabled or no record is current.</summary>
    /// <value>The current record start, or null when unavailable.</value>
    public RecordPosition? CurrentPosition => _hasCurrentRecord && !_disposed ? RecordSource?.CurrentPosition : null;
    protected IRecordSource<TProfile>? RecordSource { get; private set; }
    private ICurrentRecordSource? _currentRecordSource;
    protected BaseRecordParser<TProfile>? RecordParser => RecordSource as BaseRecordParser<TProfile>;
    private Stream? RawStream { get; }
    private Stream? ProcessedStream { get; set; }
    private StreamReader? StreamReader { get; set; }
    private bool LeaveOpen { get; }
    private readonly Func<IRecordSource<TProfile>>? _createSuppliedSource;
    private TextReader? _ownedTextReader;
    protected EncodingInfo? FileEncoding { get; set; }
    protected bool IsEof { get; set; } = false;
    private int _readInProgress;
    internal RecordWindow? Window { get; set; }
    private Func<BaseDataReader<TProfile>, RecordSelection>? _selectFileRecord;
    private bool _utf8FileInput;
    private bool _trackFileBytes;
    private bool _restartedFile;
    private (long Start, long Checkpoint)? _headerSeek;

    protected BaseDataReader(Stream stream, TProfile profile, StringMapper stringMapper, bool leaveOpen = false)
        : this(profile, stringMapper)
    {
        RawStream = stream;
        LeaveOpen = leaveOpen;
    }

    private protected BaseDataReader(TProfile profile, StringMapper stringMapper,
        Func<IRecordSource<TProfile>> createSource, TextReader? ownedTextReader)
        : this(profile, stringMapper)
    {
        _createSuppliedSource = createSource;
        _ownedTextReader = ownedTextReader;
    }

    private BaseDataReader(TProfile profile, StringMapper stringMapper)
        : base(profile, stringMapper)
    {
        Window = RecordWindow.Create(profile);
    }

    public void Initialize()
    {
        ObjectDisposedException.ThrowIf(_isClosed || _disposed, this);
        if (_initialized) return;
        if (TryInitializeSuppliedSource()) return;
        if (_utf8FileInput)
        {
            InitializeUtf8File();
            return;
        }
        PrepareStream();
        var source = CreateStreamRecordSource(ProcessedStream!, Profile);
        if (source is null)
        {
            FileEncoding ??= ShouldProbeEncoding
                ? new EncodingDetector().GetStreamEncoding(ProcessedStream!, Profile.Resource?.Encoding)
                : new EncodingInfo(Encoding.UTF8, -1);
            source = CreateCharacterSource();
        }
        CompleteInitialization(source);
    }

    private bool ShouldProbeEncoding => Profile.StreamInitialization.ProbeEncoding && ProcessedStream!.CanSeek;

    internal void UseUtf8FileInput(bool trackByteOffsets, bool restarted, long? seekAfterHeader = null)
    {
        if (_initialized) throw new InvalidOperationException("The reader has already started.");
        (_utf8FileInput, _trackFileBytes, _restartedFile) = (true, trackByteOffsets, restarted);
        _headerSeek = seekAfterHeader is long checkpoint ? (RawStream!.Position, checkpoint) : null;
        if (trackByteOffsets)
            Window = null;
    }

    internal void SelectFileRecords(Func<BaseDataReader<TProfile>, RecordSelection> select)
        => _selectFileRecord = select;

    internal NullableSpan GetLookupField(string? name, int? ordinal)
    {
        if (name is not null && !TryGetOrdinal(name, out ordinal))
            return default;
        return ordinal is int i && (uint)i < (uint)FieldCount ? GetValueOrThrow(i) : default;
    }

    private void InitializeUtf8File()
    {
        if (_headerSeek is not { } seek)
        {
            CompleteInitialization(OpenUtf8FileSource(_restartedFile));
            return;
        }

        using var source = OpenSeekHeaderSource(seek.Start);
        var header = RequireSeekHeader(source);
        header.ReadSeekHeader();
        CompleteInitialization(RestartAfterHeader(header, seek.Checkpoint));
    }

    private async ValueTask InitializeUtf8FileAsync(CancellationToken cancellationToken)
    {
        if (_headerSeek is not { } seek)
        {
            CompleteInitialization(OpenUtf8FileSource(_restartedFile));
            return;
        }

        using var source = OpenSeekHeaderSource(seek.Start);
        var header = RequireSeekHeader(source);
        await header.ReadSeekHeaderAsync(cancellationToken).ConfigureAwait(false);
        CompleteInitialization(RestartAfterHeader(header, seek.Checkpoint));
    }

    private IRecordSource<TProfile> OpenSeekHeaderSource(long start)
    {
        StreamReader?.Dispose();
        RawStream!.Position = start;
        return OpenUtf8FileSource(restarted: false);
    }

    private IRecordSource<TProfile> OpenUtf8FileSource(bool restarted)
    {
        ProcessedStream = RawStream;
        StreamReader = new Utf8FileStreamReader(RawStream!, _trackFileBytes, restarted);
        return CreateRecordSource(StreamReader, Profile);
    }

    private IRecordSource<TProfile> RestartAfterHeader(IFileHeaderSource header, long offset)
    {
        // A new text reader discards read-ahead bytes from the header without closing the file.
        StreamReader!.Dispose();
        RawStream!.Seek(offset, SeekOrigin.Begin);
        var source = OpenUtf8FileSource(restarted: true);
        try
        {
            RequireSeekHeader(source).CopySeekHeaderFrom(header);
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private static IFileHeaderSource RequireSeekHeader(IRecordSource<TProfile> source)
        => source as IFileHeaderSource ?? throw new InvalidOperationException("The record source cannot restore its header for a seek.");

    private void PrepareStream()
    {
        if (FileEncoding is null && !string.IsNullOrEmpty(Profile.Resource?.Encoding))
            FileEncoding = new(Encoding.GetEncoding(Profile.Resource.Encoding), -1);

        if (!string.IsNullOrEmpty(Profile.Resource?.Compression))
        {
            var factory = (FileEncoding?.BomBytesCount ?? 0) < 0
                ? DecompressorFactory.Streaming()
                : DecompressorFactory.Buffered();
            ProcessedStream = factory.GetDecompressor(Profile.Resource.Compression).Decompress(RawStream!);
        }
        else
        {
            ProcessedStream = RawStream;
        }
    }

    private IRecordSource<TProfile> CreateCharacterSource()
    {
        // Let StreamReader consume its matching preamble once. Skipping it here
        // as well could discard a following U+FEFF that is actual field data.
        // A custom BOM length without a matching encoding preamble is skipped explicitly.
        if (FileEncoding!.BomBytesCount >= 0 && ProcessedStream!.CanSeek)
        {
            ProcessedStream.Position = FileEncoding.BomBytesCount == FileEncoding.Encoding.Preamble.Length
                ? 0 : FileEncoding.BomBytesCount;
        }

        StreamReader = new StreamReader(ProcessedStream!, FileEncoding.Encoding,
            FileEncoding.BomBytesCount < 0, bufferSize: 1024, leaveOpen: true);
        return CreateRecordSource(StreamReader, Profile);
    }

    private void CompleteInitialization(IRecordSource<TProfile> source)
    {
        IsEof = false;
        RowCount = 0;
        RecordSource = source;
        // Source capability is fixed for this reader's lifetime. Do the type and
        // eligibility checks once, rather than on every synchronous/async row.
        _currentRecordSource = source is ICurrentRecordSource { SupportsCurrentRecord: true } current ? current : null;
        CharacterRecordSource = source as ICharacterRecordSource;
        IndexedRecordSource = source is Utf8RecordSource { CanDeferRecord: true } utf8 ? utf8 : null;
        _initialized = true;
    }

    private bool TryInitializeSuppliedSource()
    {
        if (_createSuppliedSource is null)
            return false;
        CompleteInitialization(_createSuppliedSource());
        return true;
    }

    private protected void ReplaceRecordSource(IRecordSource<TProfile> source)
    {
        InvalidateDeferredRecord();
        RecordSource?.Dispose();
        CompleteInitialization(source);
    }

    protected virtual IRecordSource<TProfile> CreateRecordSource(StreamReader reader, TProfile profile)
        => CreateRecordParser(reader, profile);

    protected virtual IRecordSource<TProfile>? CreateStreamRecordSource(Stream stream, TProfile profile) => null;

    protected virtual ValueTask<IRecordSource<TProfile>?> CreateStreamRecordSourceAsync(Stream stream, TProfile profile, CancellationToken cancellationToken)
        => ValueTask.FromResult<IRecordSource<TProfile>?>(null);

    protected virtual BaseRecordParser<TProfile> CreateRecordParser(StreamReader reader, TProfile profile)
        => throw new NotSupportedException("Override CreateRecordSource or CreateRecordParser to provide records.");

    public bool Read()
    {
        EnterRead();
        try
        {
            _hasCurrentRecord = false;
            if (Window?.IsComplete == true) return false;
            Initialize();
            do
            {
                _hasCurrentRecord = false;
                RestoreComputedSourceLayout();
                ResetComputedFields();
                ResetRowValues();
                _hasCurrentRecord = !IsEof && ReadCore();
                if (!_hasCurrentRecord) return false;
            } while (!AcceptCurrentRow() || Window?.Accept() == false);
            CompleteComputedLayout();
            return true;
        }
        finally
        {
            ExitRead();
        }
    }

    private RowView? _filterView;

    private protected void PrepareBufferedRow()
    {
        _hasCurrentRecord = false;
        ResetComputedFields();
        ResetRowValues();
    }

    private protected void ActivateBufferedRow() => _hasCurrentRecord = true;

    private protected bool AcceptBufferedRow()
    {
        ActivateBufferedRow();
        return AcceptCurrentRow() && Window?.Accept() != false;
    }

    private bool AcceptCurrentRow()
    {
        if (_trackFileBytes) return true;
        if (_selectFileRecord is null && RowFilters.Count == 0) return true;

        EnterSourceFields();
        try
        {
            return (_selectFileRecord is null || AcceptSelectedRecord()) && AcceptFilters();
        }
        finally { ExitSourceFields(); }
    }

    private protected virtual void EnterSourceFields() { }
    private protected virtual void ExitSourceFields() { }

    private bool AcceptFilters()
    {
        var filters = RowFilters;
        if (filters.Count == 0) return true;
        var view = _filterView ??= new RowView(this);
        view.Active = true;
        try
        {
            for (var index = 0; index < filters.Count; index++)
            {
                if (!AcceptFilter(filters[index], view)) return false;
            }
            return true;
        }
        catch
        {
            _hasCurrentRecord = false;
            throw;
        }
        finally { view.Active = false; }
    }

    private bool AcceptFilter(ReaderFilter filter, RowView view)
    {
        if (filter.RowPredicate is { } row)
            return row(view);

        var ordinal = filter.Column is { } column ? view.GetOrdinal(column) : filter.Ordinal;
        view.Validate(ordinal);
        if (filter.SpanPredicate is not { } span)
            return filter.ValuePredicate!(view, ordinal);

        var value = GetValueOrThrow(ordinal);
        return value.HasValue && span(value.Value);
    }

    private bool AcceptSelectedRecord()
    {
        try
        {
            var decision = _selectFileRecord!(this);
            if (decision == RecordSelection.Stop)
                IsEof = true;
            return decision == RecordSelection.Include;
        }
        catch
        {
            _hasCurrentRecord = false;
            throw;
        }
    }

    private sealed class RowView(BaseDataReader<TProfile> reader) : IRowView
    {
        internal bool Active;
        private readonly Dictionary<string, int> _ordinals = new(StringComparer.Ordinal);
        private string[]? _fields;
        private void Check()
        {
            if (!Active) throw new InvalidOperationException("The row view is valid only during its filter call.");
        }
        internal void Validate(int i)
        {
            Check();
            if ((uint)i >= (uint)reader.FieldCount) throw new ArgumentOutOfRangeException(nameof(i));
        }
        public int FieldCount { get { Check(); return reader.FieldCount; } }
        public string GetName(int i) { Validate(i); return reader.GetName(i); }
        public int GetOrdinal(string name)
        {
            Check();
            if (!ReferenceEquals(_fields, reader.Fields))
            {
                _fields = reader.Fields;
                _ordinals.Clear();
            }
            if (!_ordinals.TryGetValue(name, out var i)) _ordinals.Add(name, i = reader.GetOrdinal(name));
            return i;
        }
        public bool IsDBNull(int i) { Validate(i); return reader.IsDBNull(i); }
        public bool IsDBNull(string name) => IsDBNull(GetOrdinal(name));
        public object GetValue(int i) { Validate(i); return reader.GetValue(i); }
        public object GetValue(string name) => GetValue(GetOrdinal(name));
        public T GetFieldValue<T>(int i) { Validate(i); return reader.GetFieldValue<T>(i); }
        public T GetFieldValue<T>(string name) => GetFieldValue<T>(GetOrdinal(name));
        public T GetFieldValue<T>(int i, ParseSpan<T> parser) { Validate(i); return reader.GetFieldValue(i, parser); }
        public T GetFieldValue<T>(string name, ParseSpan<T> parser) => GetFieldValue(GetOrdinal(name), parser);
    }

    protected abstract bool ReadCore();

    // Prefer borrowed current-record transport. Public/custom sources retain their
    // existing virtual entry points and ownership behavior through the fallback.
    private protected CurrentRecordResult ReadSource()
    {
        if (_currentRecordSource is { } source)
            return source.ReadCurrent();
        var eof = RecordSource!.IsEndOfFile(out var record, out var state);
        return new(eof, record.Current, state);
    }

    private protected ValueTask<CurrentRecordResult> ReadSourceAsync(CancellationToken cancellationToken)
    {
        if (_currentRecordSource is { } source)
            return source.ReadCurrentAsync(cancellationToken);
        return ReadPublicSourceAsync(cancellationToken);
    }

    private protected ICurrentRecordSource? CurrentRecordSource => _currentRecordSource;
    private protected ICharacterRecordSource? CharacterRecordSource { get; private set; }
    private protected Utf8RecordSource? IndexedRecordSource { get; private set; }

    private async ValueTask<CurrentRecordResult> ReadPublicSourceAsync(CancellationToken cancellationToken)
    {
        var result = await RecordSource!.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new(result.IsEndOfFile, result.Record.Current, result.State);
    }

    protected override void EnsureValidationRecord()
    {
        if (!HasActiveRecord)
            throw new InvalidOperationException("No current record is available.");
    }

    public async Task<bool> ReadAsync(CancellationToken cancellationToken = default)
    {
        EnterRead();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            _hasCurrentRecord = false;
            if (Window?.IsComplete == true) return false;
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                _hasCurrentRecord = false;
                RestoreComputedSourceLayout();
                ResetComputedFields();
                ResetRowValues();
                _hasCurrentRecord = !IsEof && await ReadCoreAsync(cancellationToken).ConfigureAwait(false);
                if (!_hasCurrentRecord) return false;
            } while (!AcceptCurrentRow() || Window?.Accept() == false);
            CompleteComputedLayout();
            return true;
        }
        finally
        {
            ExitRead();
        }
    }

    protected virtual ValueTask<bool> ReadCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadCore());
    }

    private void EnterRead()
    {
        if (Interlocked.CompareExchange(ref _readInProgress, 1, 0) != 0)
            throw new InvalidOperationException("Concurrent Read and ReadAsync calls are not supported.");
    }

    private void ExitRead() => Volatile.Write(ref _readInProgress, 0);

    private protected async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_isClosed || _disposed, this);
        if (_initialized) return;
        if (TryInitializeSuppliedSource()) return;
        if (_utf8FileInput)
        {
            await InitializeUtf8FileAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        PrepareStream();
        var source = await CreateStreamRecordSourceAsync(ProcessedStream!, Profile, cancellationToken).ConfigureAwait(false);
        if (source is null)
        {
            FileEncoding ??= ShouldProbeEncoding
                ? await new EncodingDetector().GetStreamEncodingAsync(ProcessedStream!, Profile.Resource?.Encoding, cancellationToken).ConfigureAwait(false)
                : new EncodingInfo(Encoding.UTF8, -1);
            source = CreateCharacterSource();
        }
        CompleteInitialization(source);
    }

    public int Depth => 1;

    public bool IsClosed => _isClosed;

    public int RecordsAffected => 0;

    public DataTable? GetSchemaTable() => throw new NotImplementedException();

    public bool NextResult() => throw new NotImplementedException();

    public void Close()
    {
        _hasCurrentRecord = false;
        if (!_isClosed)
        {
            _isClosed = true;
            DisposeRecordSource();
            StreamReader?.Dispose();
            if (ProcessedStream is not null && ProcessedStream != RawStream)
                ProcessedStream.Dispose();
            if (!LeaveOpen)
                RawStream?.Dispose();
        }
    }

    private bool _disposed = false;
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        DisposeRecordSource();
        StreamReader?.Dispose();
        if (ProcessedStream is not null && ProcessedStream != RawStream)
            await ProcessedStream.DisposeAsync().ConfigureAwait(false);
        if (!LeaveOpen && RawStream is not null)
            await RawStream.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        _disposed = true;

        if (disposing)
        {
            // free managed resources
            DisposeRecordSource();
            StreamReader?.Dispose();
            if (ProcessedStream is not null && ProcessedStream != RawStream)
                ProcessedStream.Dispose();
            if (!LeaveOpen)
                RawStream?.Dispose();
        }
    }

    private void DisposeRecordSource()
    {
        InvalidateDeferredRecord();
        var ownedTextReader = _ownedTextReader;
        _ownedTextReader = null;
        try
        {
            RecordSource?.Dispose();
        }
        finally
        {
            ownedTextReader?.Dispose();
        }
    }
    ~BaseDataReader()
    {
        Dispose(false);
    }
}
