using System.Data;

namespace PocketCsvReader;

public partial class CsvReader
{
    public override CsvBatchDataReader ToDataReader(ReaderSource source)
        => CsvBatchDataReader.FromSource(source, Profile, GetType().Name);

    public new CsvBatchDataReader ToDataReader() => ToDataReader(BoundSource);

    protected override CsvDataReader GetSourceRecord(IAsyncDataReader rows)
        => ((CsvBatchDataReader)rows).CurrentCsvRow!;

    public IEnumerable<T> To<T>(ReaderSource source, SpanMapper<T>? spanMapper = null)
        => MapSourceRows(source, CreateObjectMapper(spanMapper));

    public IEnumerable<T> To<T>(SpanMapper<T>? spanMapper = null) => To(BoundSource, spanMapper);

    public IAsyncEnumerable<T> ToAsync<T>(ReaderSource source, SpanMapper<T>? spanMapper = null,
        CancellationToken cancellationToken = default)
        => MapSourceRowsAsync(source, CreateObjectMapper(spanMapper), cancellationToken);

    public IAsyncEnumerable<T> ToAsync<T>(SpanMapper<T>? spanMapper = null, CancellationToken cancellationToken = default)
        => ToAsync(BoundSource, spanMapper, cancellationToken);

    public IEnumerable<T> MapRows<T>(ReaderSource source, Func<IDataRecord, T> map,
        CancellationToken cancellationToken = default)
        => MapSourceRows(source, map, cancellationToken);

    public IEnumerable<T> MapRows<T>(Func<IDataRecord, T> map, CancellationToken cancellationToken = default)
        => MapRows(BoundSource, map, cancellationToken);

    public IAsyncEnumerable<T> MapRowsAsync<T>(ReaderSource source, Func<IDataRecord, T> map,
        CancellationToken cancellationToken = default)
        => MapSourceRowsAsync(source, map, cancellationToken);

    public IAsyncEnumerable<T> MapRowsAsync<T>(Func<IDataRecord, T> map, CancellationToken cancellationToken = default)
        => MapRowsAsync(BoundSource, map, cancellationToken);

    public DataTable ToDataTable(ReaderSource source, DataTableColumnTypes columnTypes)
    {
        using var rows = (CsvDataReader)OpenSource(source, useAsync: false, default).GetAwaiter().GetResult();
        return DataReaderMaterializer.ToDataTable(rows, columnTypes);
    }

    public DataTable ToDataTable(DataTableColumnTypes columnTypes) => ToDataTable(BoundSource, columnTypes);
}
