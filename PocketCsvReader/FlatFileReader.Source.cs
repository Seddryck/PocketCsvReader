using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace PocketCsvReader;

public abstract partial class FlatFileReader<TProfile, TDataReader>
    where TProfile : IProfile
    where TDataReader : IDataReader
{
    protected virtual bool SupportsDecodedInput => false;

    protected virtual TDataReader CreateDataReader(TextReader reader, bool leaveOpen)
        => throw new NotSupportedException("This data reader does not accept decoded input.");

    internal bool AllowsText => SupportsDecodedInput && Profile.Extractors.Count == 0;
    private string SourceReaderName => GetType().Name;

    /// <summary>Reads the source on demand, using a separate parser for each input.</summary>
    public virtual IAsyncDataReader ToDataReader(ReaderSource source) => CreateSourceBatch(source);

    public IAsyncDataReader ToDataReader() => ToDataReader(BoundSource);

    public DbDataReader ToDbDataReader(ReaderSource source) => new DbDataReaderAdapter(ToDataReader(source));

    public DbDataReader ToDbDataReader() => ToDbDataReader(BoundSource);

    public DataTable ToDataTable(ReaderSource source)
    {
        using var rows = OpenSource(source, useAsync: false, default).GetAwaiter().GetResult();
        return DataReaderMaterializer.ToDataTable(rows, validateLayout: rows is not CsvDataReader);
    }

    public DataTable ToDataTable() => ToDataTable(BoundSource);

    public IEnumerable<string?[]> ToArrayString(ReaderSource source)
        => MaterializeSource(source, DataReaderMaterializer.ToStringArrays);

    public IEnumerable<string?[]> ToArrayString() => ToArrayString(BoundSource);

    public IEnumerable<dynamic> ToDynamic(ReaderSource source)
        => MaterializeSource(source, DataReaderMaterializer.ToDynamic);

    public IEnumerable<dynamic> ToDynamic() => ToDynamic(BoundSource);

    public IEnumerable<IReadOnlyDictionary<string, object?>> ToDictionaries(ReaderSource source)
        => MaterializeSource(source, DataReaderMaterializer.ToDictionaries);

    public IEnumerable<IReadOnlyDictionary<string, object?>> ToDictionaries() => ToDictionaries(BoundSource);

    public IEnumerable<object?[]> ToObjectArrays(ReaderSource source)
        => MaterializeSource(source, DataReaderMaterializer.ToObjectArrays);

    public IEnumerable<object?[]> ToObjectArrays() => ToObjectArrays(BoundSource);

    internal void ValidateSource(ReaderSource source, bool useAsync, bool single = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate(SourceReaderName, AllowsText, useAsync, single);
    }

    internal ValueTask<IAsyncDataReader> OpenSource(ReaderSource source, bool useAsync, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        var input = source.GetSingle(SourceReaderName, AllowsText, useAsync);
        return OpenSource(input, useAsync, token);
    }

    internal ValueTask<IAsyncDataReader> OpenSource(ReaderSource.Input input, bool useAsync, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        input.Validate(SourceReaderName, AllowsText, useAsync);
        return input.OpenText is not null
            ? new(CreateSourceDataReader(input, null))
            : ReaderSourceOperations.UseBytes(input, SourceReaderName, useAsync, seekable: false, token,
                stream => new ValueTask<IAsyncDataReader>(CreateSourceDataReader(input, stream)));
    }

    private FlatFileBatchDataReader CreateSourceBatch(ReaderSource source)
    {
        var window = RecordWindow.Create(Profile);
        return ReaderSourceOperations.CreateBatch(source, SourceReaderName, AllowsText, (input, stream) =>
        {
            var rows = CreateSourceDataReader(input, stream);
            if (rows is BaseDataReader<TProfile> dataReader)
                dataReader.Window = window;
            return rows;
        }, window);
    }

    private IAsyncDataReader CreateSourceDataReader(ReaderSource.Input input, Stream? stream)
    {
        if (input.OpenText is not { } openText)
            return RequireAsync(CreateDataReader(stream!));

        var reader = openText();
        try
        {
            return RequireAsync(CreateDataReader(reader, input.LeaveTextOpen));
        }
        catch
        {
            if (!input.LeaveTextOpen)
                reader.Dispose();
            throw;
        }
    }

    private static IAsyncDataReader RequireAsync(TDataReader reader)
    {
        if (reader is IAsyncDataReader asyncReader)
            return asyncReader;
        reader.Dispose();
        throw new NotSupportedException($"{typeof(TDataReader).Name} must implement {nameof(IAsyncDataReader)}.");
    }

    private IEnumerable<T> MaterializeSource<T>(ReaderSource source, Func<IDataReader, IEnumerable<T>> materialize)
    {
        ValidateSource(source, useAsync: false);
        return Read();

        IEnumerable<T> Read()
        {
            using var rows = ToDataReader(source);
            foreach (var value in materialize(rows))
                yield return value;
        }
    }

    protected virtual TDataReader GetSourceRecord(IAsyncDataReader rows)
        => (TDataReader)((FlatFileBatchDataReader)rows).Current;

    /// <summary>Lazily maps each row using the concrete data reader, or uses constructor mapping when the mapper is null.</summary>
    public IEnumerable<T> To<T>(ReaderSource source, Func<TDataReader, T>? mapper = null)
        => mapper is null ? RowReaderExtensions.To<T>(this, source) : MapSourceRows(source, mapper);

    /// <summary>Lazily maps each row from the bound source, or uses constructor mapping when the mapper is null.</summary>
    public IEnumerable<T> To<T>(Func<TDataReader, T>? mapper = null) => To(BoundSource, mapper);

    /// <summary>Asynchronously reads rows and maps each one using the concrete data reader.</summary>
    /// <remarks>The callback runs sequentially and must not retain the current reader. A null mapper uses constructor mapping.</remarks>
    public IAsyncEnumerable<T> ToAsync<T>(ReaderSource source, Func<TDataReader, T>? mapper,
        CancellationToken cancellationToken = default)
        => mapper is null ? RowReaderExtensions.ToAsync<T>(this, source, cancellationToken: cancellationToken)
            : MapSourceRowsAsync(source, mapper, cancellationToken);

    /// <summary>Asynchronously maps rows from the bound source.</summary>
    public IAsyncEnumerable<T> ToAsync<T>(Func<TDataReader, T>? mapper,
        CancellationToken cancellationToken = default)
        => ToAsync(BoundSource, mapper, cancellationToken);

    protected IEnumerable<T> MapSourceRows<T>(ReaderSource source, Func<TDataReader, T> mapper,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        ValidateSource(source, useAsync: false);
        return Read();

        IEnumerable<T> Read()
        {
            using var rows = ToDataReader(source);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!rows.Read())
                    yield break;
                yield return mapper(GetSourceRecord(rows));
            }
        }
    }

    protected async IAsyncEnumerable<T> MapSourceRowsAsync<T>(ReaderSource source, Func<TDataReader, T> mapper,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        await using var rows = ToDataReader(source);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return mapper(GetSourceRecord(rows));
        }
    }
}
