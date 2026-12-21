using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace PocketCsvReader;

/// <summary>Converts any configured row reader to the common output models.</summary>
public static class RowReaderExtensions
{
    public static IEnumerable<string?[]> ToArrayString(this IRowReader reader, ReaderSource source)
        => Materialize(reader, source, DataReaderMaterializer.ToStringArrays);

    public static IEnumerable<string?[]> ToArrayString(this IRowReader reader)
        => reader.ToArrayString(GetBoundSource(reader));

    public static IEnumerable<object?[]> ToObjectArrays(this IRowReader reader, ReaderSource source)
        => Materialize(reader, source, DataReaderMaterializer.ToObjectArrays);

    public static IEnumerable<object?[]> ToObjectArrays(this IRowReader reader)
        => reader.ToObjectArrays(GetBoundSource(reader));

    public static IEnumerable<IReadOnlyDictionary<string, object?>> ToDictionaries(this IRowReader reader, ReaderSource source)
        => Materialize(reader, source, DataReaderMaterializer.ToDictionaries);

    public static IEnumerable<IReadOnlyDictionary<string, object?>> ToDictionaries(this IRowReader reader)
        => reader.ToDictionaries(GetBoundSource(reader));

    public static IEnumerable<dynamic> ToDynamic(this IRowReader reader, ReaderSource source)
        => Materialize(reader, source, DataReaderMaterializer.ToDynamic);

    public static IEnumerable<dynamic> ToDynamic(this IRowReader reader)
        => reader.ToDynamic(GetBoundSource(reader));

    /// <summary>Streams independently owned arrays of source text.</summary>
    public static IAsyncEnumerable<string?[]> ToArrayStringAsync(this IRowReader reader, ReaderSource source,
        CancellationToken cancellationToken = default)
        => reader.MapRowsAsync(source, static rows => DataReaderMaterializer.ReadStringArray(Unwrap(rows)), cancellationToken);

    public static IAsyncEnumerable<string?[]> ToArrayStringAsync(this IRowReader reader,
        CancellationToken cancellationToken = default)
        => reader.ToArrayStringAsync(GetBoundSource(reader), cancellationToken);

    /// <summary>Streams independently owned arrays of parsed values.</summary>
    public static IAsyncEnumerable<object?[]> ToObjectArraysAsync(this IRowReader reader, ReaderSource source,
        CancellationToken cancellationToken = default)
        => reader.MapRowsAsync(source, static rows => DataReaderMaterializer.ReadObjectArray(Unwrap(rows)), cancellationToken);

    public static IAsyncEnumerable<object?[]> ToObjectArraysAsync(this IRowReader reader,
        CancellationToken cancellationToken = default)
        => reader.ToObjectArraysAsync(GetBoundSource(reader), cancellationToken);

    /// <summary>Streams parsed values by field name.</summary>
    public static IAsyncEnumerable<IReadOnlyDictionary<string, object?>> ToDictionariesAsync(this IRowReader reader,
        ReaderSource source, CancellationToken cancellationToken = default)
        => reader.MapRowsAsync(source, static rows => DataReaderMaterializer.ReadDictionary(Unwrap(rows)), cancellationToken);

    public static IAsyncEnumerable<IReadOnlyDictionary<string, object?>> ToDictionariesAsync(this IRowReader reader,
        CancellationToken cancellationToken = default)
        => reader.ToDictionariesAsync(GetBoundSource(reader), cancellationToken);

    /// <summary>Streams dynamic objects with a member for each field.</summary>
    public static IAsyncEnumerable<dynamic> ToDynamicAsync(this IRowReader reader, ReaderSource source,
        CancellationToken cancellationToken = default)
        => reader.MapRowsAsync<dynamic>(source, static rows => DataReaderMaterializer.ReadDynamic(Unwrap(rows)), cancellationToken);

    public static IAsyncEnumerable<dynamic> ToDynamicAsync(this IRowReader reader,
        CancellationToken cancellationToken = default)
        => reader.ToDynamicAsync(GetBoundSource(reader), cancellationToken);

    public static DbDataReader ToDbDataReader(this IRowReader reader) => reader.ToDbDataReader(GetBoundSource(reader));

    public static ValueTask<DbDataReader> ToDbDataReaderAsync(this IRowReader reader, ReaderSource source,
        CancellationToken cancellationToken = default)
        => reader.ToDbDataReaderAsync(source, cancellationToken);

    public static ValueTask<DbDataReader> ToDbDataReaderAsync(this IRowReader reader,
        CancellationToken cancellationToken = default)
        => reader.ToDbDataReaderAsync(GetBoundSource(reader), cancellationToken);

    public static DataTable ToDataTable(this IRowReader reader, ReaderSource source)
        => reader.ToDataTable(source, DataTableColumnTypes.Text);

    public static DataTable ToDataTable(this IRowReader reader, ReaderSource source, DataTableColumnTypes columnTypes)
    {
        ValidateSource(reader, source, useAsync: false, single: true);
        DataReaderMaterializer.ValidateColumnTypes(columnTypes);
        if (columnTypes == DataTableColumnTypes.Schema && reader is CsvReader csv)
            return csv.ToDataTable(source, columnTypes);

        using var rows = reader.ToDbDataReader(source);
        return DataReaderMaterializer.ToDataTable(Unwrap(rows), validateLayout: true, columnTypes);
    }

    public static DataTable ToDataTable(this IRowReader reader) => reader.ToDataTable(GetBoundSource(reader));

    public static DataTable ToDataTable(this IRowReader reader, DataTableColumnTypes columnTypes)
        => reader.ToDataTable(GetBoundSource(reader), columnTypes);

    /// <summary>Maps the current row. Copy values needed after advancing to the next row.</summary>
    public static IEnumerable<T> MapRows<T>(this IRowReader reader, ReaderSource source, Func<DbDataReader, T> map,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(map);
        ValidateSource(reader, source, useAsync: false);
        return MapRows(() => reader.ToDbDataReader(source), map, cancellationToken);
    }

    internal static IEnumerable<T> MapRows<T>(Func<DbDataReader> open, Func<DbDataReader, T> map,
        CancellationToken cancellationToken = default)
    {
        return Read();

        IEnumerable<T> Read()
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var rows = open();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!rows.Read())
                    yield break;
                yield return map(rows);
            }
        }
    }

    public static IEnumerable<T> MapRows<T>(this IRowReader reader, Func<DbDataReader, T> map,
        CancellationToken cancellationToken = default)
        => reader.MapRows(GetBoundSource(reader), map, cancellationToken);

    /// <summary>Maps rows using the underlying row reader's asynchronous read API.</summary>
    public static IAsyncEnumerable<T> MapRowsAsync<T>(this IRowReader reader, ReaderSource source,
        Func<DbDataReader, T> map, CancellationToken cancellationToken = default)
        => MapRowsAsync(token => reader.ToDbDataReaderAsync(source, token), map, cancellationToken,
            () =>
            {
                ArgumentNullException.ThrowIfNull(map);
                ValidateSource(reader, source, useAsync: true);
            });

    internal static async IAsyncEnumerable<T> MapRowsAsync<T>(Func<CancellationToken, ValueTask<DbDataReader>> open,
        Func<DbDataReader, T> map, [EnumeratorCancellation] CancellationToken cancellationToken = default, Action? validate = null)
    {
        validate?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        await using var rows = await open(cancellationToken).ConfigureAwait(false);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return map(rows);
        }
    }

    public static IAsyncEnumerable<T> MapRowsAsync<T>(this IRowReader reader, Func<DbDataReader, T> map,
        CancellationToken cancellationToken = default)
        => reader.MapRowsAsync(GetBoundSource(reader), map, cancellationToken);

    /// <summary>Maps columns in order to a public constructor, or invokes the supplied mapper.</summary>
    public static IEnumerable<T> To<T>(this IRowReader reader, ReaderSource source, Func<DbDataReader, T>? mapper = null)
        => reader.MapRows(source, mapper ?? RowConstructor<T>.Map);

    public static IEnumerable<T> To<T>(this IRowReader reader, Func<DbDataReader, T>? mapper = null)
        => reader.To(GetBoundSource(reader), mapper);

    public static IAsyncEnumerable<T> ToAsync<T>(this IRowReader reader, ReaderSource source,
        Func<DbDataReader, T>? mapper = null, CancellationToken cancellationToken = default)
        => reader.MapRowsAsync(source, mapper ?? RowConstructor<T>.Map, cancellationToken);

    public static IAsyncEnumerable<T> ToAsync<T>(this IRowReader reader, Func<DbDataReader, T>? mapper = null,
        CancellationToken cancellationToken = default)
        => reader.ToAsync(GetBoundSource(reader), mapper, cancellationToken);

    internal static ReaderSource GetBoundSource(IRowReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return reader is ReaderWithSource bound ? bound.BoundSource
            : throw new InvalidOperationException("Supply an input source for this reader.");
    }

    internal static void ValidateSource(IRowReader reader, ReaderSource source, bool useAsync, bool single = false)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(source);
        source.Validate(reader.GetType().Name, allowsText: true, useAsync, single);
    }

    private static IDataReader Unwrap(DbDataReader rows)
        => rows is DbDataReaderAdapter { InnerReader: CsvBatchDataReader or FlatFileBatchDataReader } adapter
            ? adapter.InnerReader : rows;

    private static IEnumerable<T> Materialize<T>(IRowReader reader, ReaderSource source,
        Func<IDataReader, IEnumerable<T>> materialize)
    {
        ValidateSource(reader, source, useAsync: false);
        return Read();

        IEnumerable<T> Read()
        {
            using var rows = reader.ToDbDataReader(source);
            foreach (var row in materialize(Unwrap(rows)))
                yield return row;
        }
    }
}
