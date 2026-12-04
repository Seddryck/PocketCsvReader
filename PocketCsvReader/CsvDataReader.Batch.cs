using PocketCsvReader.FieldParsing;

namespace PocketCsvReader;

public partial class CsvDataReader
{
    private bool _batchWorker;
    private bool _copyBatchRows;
    private bool _batchHeaderRead;
    private Utf8FieldBuffer? _batchRowDecoder;
    private FieldEscaper? _batchFieldEscaper;
    private int[]? _batchSelectedOrdinals;
    private int[]? _batchPackedOrdinals;
    private int? _batchSourceFieldCount;

    private void BindBatchProjection()
    {
        _batchSelectedOrdinals = null;
        _batchPackedOrdinals = null;
        // Filters and computed fields can read source columns outside the projection.
        // Array fields keep their nested span metadata on the full-record path.
        if (_projectedOrdinals is null || Profile.Filters.Count != 0 || HasComputedFields
            || Profile.Dialect.ArrayDelimiter is not null)
            return;

        var selected = _projectedOrdinals.Distinct().Order().ToArray();
        if (selected.Length == SourceHeaders!.Length)
            return;

        _batchSelectedOrdinals = selected;
        _batchPackedOrdinals = Array.ConvertAll(_projectedOrdinals, ordinal => Array.BinarySearch(selected, ordinal));
    }

    internal long? CurrentSourceRecordNumber =>
        (RecordSource as IPositionSource)?.Tracker?.CurrentRecordNumber;

    internal async ValueTask PrepareBatchInputAsync(string[]? inheritedHeaders, bool useAsync, CancellationToken token,
        bool copyRows)
    {
        _batchWorker = true;
        _copyBatchRows = copyRows;
        if (inheritedHeaders is not null)
            SetHeaders(inheritedHeaders);

        if (useAsync)
            await InitializeAsync(token).ConfigureAwait(false);
        else
            Initialize();

        if (NeedsHeader(firstRow: true))
        {
            RegisterHeader(useAsync
                ? await CsvHeaders.ReadAsync(RecordSource!, token).ConfigureAwait(false)
                : CsvHeaders.Read(RecordSource!));
            _batchHeaderRead = true;
        }
    }

    internal bool ReadBatchInput() => ReadRow();

    internal ValueTask<bool> ReadBatchInputAsync(CancellationToken token) => ReadRowAsync(token);

    internal void ActivateWorkerRow()
    {
        PrepareBufferedRow();
        ActivateBufferedRow();
    }

    internal CsvRowSource GetBatchSource(int inputIndex, string? fileName)
        => new(inputIndex, fileName, CurrentSourceRecordNumber ?? RowCount, RecordSource!.CurrentPosition);

    internal CsvParallelRow CopyBatchInput(CsvBatchStorage storage, int inputIndex, string? fileName)
    {
        var source = GetBatchSource(inputIndex, fileName);
        var record = CopyCurrentCsvRecord(storage, _batchSelectedOrdinals, out var sourceFieldCount);
        return new(record, source, RowCount, sourceFieldCount);
    }

    internal bool LoadBatchRow(CsvParallelRow row, string[] headers, CsvBatchStorage storage, Utf8FieldBuffer decoder)
    {
        PrepareBufferedRow();
        if (!ReferenceEquals(headers, SourceHeaders))
        {
            ResetFieldCaches();
            SetHeaders(headers);
            BindBatchProjection();
        }

        _batchSourceFieldCount = row.SourceFieldCount;
        _batchRowDecoder = row.Record.Utf8 ? decoder : null;
        RowCount = row.RowCount;
        SetRecord(storage.Borrow(row.Record, decoder));
        // The worker checked the original row width before copying the payload.
        AdvanceRowNumber();
        return AcceptBufferedRow();
    }

    internal bool CanHandOffRows => IndexedRecordSource is not null && Profile.Schema is null
        && Window is null && !HasRowNumber && !HasComputedFields && _projectedOrdinals is null
        && Profile.Dialect.CommentRows is not { Length: > 0 };

    internal CsvUtf8Batch? TryTakeRowBatch(out int previousRowCount)
    {
        previousRowCount = RowCount;
        if (IsEof || Fields is null || IndexedRecordSource!.TryTakeBufferedRows(Fields.Length) is not { } batch)
            return null;

        // The producing cursor will advance again before it is read. Drop any
        // earlier row view now that its offsets can belong to a mapper.
        SetRecord(default(CurrentRecord));
        RowCount += batch.Count;
        return batch;
    }

    internal BufferedCsvRow CopyAcceptedRow(CsvBatchStorage storage)
        => new(CopyCurrentCsvRecord(storage, selectedOrdinals: null, out _), RowCount, CurrentRowNumber);

    internal void LoadAcceptedRow(BufferedCsvRow row, CsvBatchStorage storage, Utf8FieldBuffer decoder)
        => LoadAcceptedRow(storage.Borrow(row.Record, decoder), row.RowCount, row.RowNumber, decoder);

    internal void LoadAcceptedRow(CurrentRecord record, int rowCount, int rowNumber, Utf8FieldBuffer decoder)
    {
        PrepareBufferedRow();
        _batchRowDecoder = record.IsUtf8 ? decoder : null;
        RowCount = rowCount;
        CurrentRowNumber = rowNumber;
        SetRecord(record, copyMetadataOnMaterialization: true);
        ActivateBufferedRow();
    }

    internal void ClearBatchRow()
    {
        PrepareBufferedRow();
        SetRecord(default(CurrentRecord));
    }
}

internal readonly record struct CsvParallelRow(CsvBatchRecord Record, CsvRowSource Source, int RowCount, int SourceFieldCount);
internal readonly record struct BufferedCsvRow(CsvBatchRecord Record, int RowCount, int RowNumber);
