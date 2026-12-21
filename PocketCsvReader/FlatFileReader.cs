using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;

namespace PocketCsvReader;

public abstract partial class FlatFileReader<TProfile, TDataReader> : ReaderWithSource, IRowReader
    where TProfile : IProfile
    where TDataReader : IDataReader
{
    protected internal TProfile Profile { get; }

    protected FlatFileReader(TProfile profile)
        => Profile = profile ?? throw new ArgumentNullException(nameof(profile));

    protected abstract int StreamBufferSize { get; }

    protected abstract TDataReader CreateDataReader(Stream stream);

    internal int FileBufferSize => StreamBufferSize;

    // A source opts in only when a fresh parser can restart at an arbitrary record boundary.
    internal virtual IEnumerable<string?>? SeekConfiguration => null;
    internal virtual bool ReadsHeaderBeforeSeek => false;

    public TDataReader ToDataReader(string filename)
    {
        var stream = OpenRead(filename);
        try
        {
            return CreateDataReader(stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public TDataReader ToDataReader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return CreateDataReader(stream);
    }

    /// <summary>Opens a flat file as a standard <see cref="DbDataReader"/>.</summary>
    [Obsolete(LegacyReaderOverloads.File)]
    public DbDataReader ToDbDataReader(string filename)
        => Adapt(ToDataReader(filename));

    /// <summary>Reads a flat-file stream as a standard <see cref="DbDataReader"/>.</summary>
    [Obsolete(LegacyReaderOverloads.OwnedStream)]
    public DbDataReader ToDbDataReader(Stream stream)
        => Adapt(ToDataReader(stream));

    [Obsolete(LegacyReaderOverloads.File)]
    public DataTable ToDataTable(string filename)
    {
        using var reader = ToDataReader(filename);
        return DataReaderMaterializer.ToDataTable(reader);
    }

    [Obsolete(LegacyReaderOverloads.OwnedStream)]
    public DataTable ToDataTable(Stream stream)
    {
        using var reader = ToDataReader(stream);
        return DataReaderMaterializer.ToDataTable(reader);
    }

    [Obsolete(LegacyReaderOverloads.File)]
    public IEnumerable<string?[]> ToArrayString(string filename)
    {
        CheckFileExists(filename);
        return MaterializeStringArrays(() => ToDataReader(filename));
    }

    [Obsolete(LegacyReaderOverloads.OwnedStream)]
    public IEnumerable<string?[]> ToArrayString(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return MaterializeStringArrays(() => ToDataReader(stream));
    }

    /// <summary>Lazily reads independently owned dynamic objects keyed by the reader's field names.</summary>
    /// <remarks>Each row is a System.Dynamic.ExpandoObject. Values use the configured parsers;
    /// database nulls become null. Duplicate names (compared ordinally) throw
    /// DuplicateNameException before yielding the row. Enumeration owns and disposes
    /// the underlying IDataReader, including its input stream.</remarks>
    [Obsolete(LegacyReaderOverloads.File)]
    public IEnumerable<dynamic> ToDynamic(string filename)
    {
        CheckFileExists(filename);
        return MaterializeDynamic(() => ToDataReader(filename));
    }

    /// <inheritdoc cref="ToDynamic(string)"/>
    [Obsolete(LegacyReaderOverloads.OwnedStream)]
    public IEnumerable<dynamic> ToDynamic(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return MaterializeDynamic(() => ToDataReader(stream));
    }

    private protected static IEnumerable<dynamic> MaterializeDynamic(Func<TDataReader> createReader)
    {
        using var reader = createReader();
        foreach (var row in DataReaderMaterializer.ToDynamic(reader))
            yield return row;
    }

    /// <summary>Lazily reads independently owned dictionaries keyed by the reader's field names.</summary>
    /// <remarks>Values use the configured parsers; database nulls become null. Duplicate names
    /// (compared ordinally) throw InvalidDataException. Enumeration owns and disposes the reader.</remarks>
    [Obsolete(LegacyReaderOverloads.File)]
    public IEnumerable<IReadOnlyDictionary<string, object?>> ToDictionaries(string filename)
    {
        CheckFileExists(filename);
        return MaterializeDictionaries(() => ToDataReader(filename));
    }

    /// <inheritdoc cref="ToDictionaries(string)"/>
    [Obsolete(LegacyReaderOverloads.OwnedStream)]
    public IEnumerable<IReadOnlyDictionary<string, object?>> ToDictionaries(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return MaterializeDictionaries(() => ToDataReader(stream));
    }

    private protected static IEnumerable<IReadOnlyDictionary<string, object?>> MaterializeDictionaries(Func<TDataReader> createReader)
    {
        using var reader = createReader();
        foreach (var row in DataReaderMaterializer.ToDictionaries(reader))
            yield return row;
    }

    /// <summary>Lazily reads independently owned arrays of parsed field values in reader order.</summary>
    /// <remarks>Values use the configured schema and runtime parsers; untyped fields remain strings.
    /// Database nulls become null. Record-width and error handling follow the underlying reader.
    /// Enumeration owns and disposes the reader, including its input stream.</remarks>
    [Obsolete(LegacyReaderOverloads.File)]
    public IEnumerable<object?[]> ToObjectArrays(string filename)
    {
        CheckFileExists(filename);
        return MaterializeObjectArrays(() => ToDataReader(filename));
    }

    /// <inheritdoc cref="ToObjectArrays(string)"/>
    [Obsolete(LegacyReaderOverloads.OwnedStream)]
    public IEnumerable<object?[]> ToObjectArrays(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return MaterializeObjectArrays(() => ToDataReader(stream));
    }

    private protected static IEnumerable<object?[]> MaterializeObjectArrays(Func<TDataReader> createReader)
    {
        using var reader = createReader();
        foreach (var row in DataReaderMaterializer.ToObjectArrays(reader))
            yield return row;
    }

    /// <summary>Lazily maps each row using the concrete data reader.</summary>
    /// <remarks>The callback runs sequentially and must not retain the current reader.</remarks>
    public IEnumerable<T> To<T>(string filename, Func<TDataReader, T> mapper)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        CheckFileExists(filename);
        return MapSourceRows(ReaderSource.File(filename), mapper);
    }

    /// <summary>Lazily maps each row of a stream using the concrete data reader.</summary>
    /// <remarks>The callback runs sequentially. Stream ownership follows the format's object mapping contract.</remarks>
    public IEnumerable<T> To<T>(Stream stream, Func<TDataReader, T> mapper)
    {
        var rows = MapSourceRows(ReaderSource.From(stream), mapper);
        return LeaveMappedStreamOpen ? rows : ReadOwned();

        IEnumerable<T> ReadOwned()
        {
            using (stream)
            {
                foreach (var row in rows)
                    yield return row;
            }
        }
    }

    protected virtual bool LeaveMappedStreamOpen => false;

    /// <summary>Asynchronously maps each row of a file using the concrete data reader.</summary>
    public IAsyncEnumerable<T> ToAsync<T>(string filename, Func<TDataReader, T> mapper,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        return MapSourceRowsAsync(ReaderSource.File(filename), mapper, cancellationToken);
    }

    /// <summary>Asynchronously maps each row of a stream using the concrete data reader.</summary>
    /// <remarks>Stream ownership follows the format's object mapping contract.</remarks>
    public IAsyncEnumerable<T> ToAsync<T>(Stream stream, Func<TDataReader, T> mapper,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapper);
        var source = ReaderSource.From(stream);
        return LeaveMappedStreamOpen ? MapSourceRowsAsync(source, mapper, cancellationToken) : ReadOwned(cancellationToken);

        async IAsyncEnumerable<T> ReadOwned([EnumeratorCancellation] CancellationToken token)
        {
            await using var owned = stream;
            await foreach (var row in MapSourceRowsAsync(source, mapper, token).ConfigureAwait(false))
                yield return row;
        }
    }

    protected Stream OpenRead(string filename)
    {
        CheckFileExists(filename);
        return new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize);
    }

    protected virtual void CheckFileExists(string filename)
    {
        if (!File.Exists(filename))
            throw new FileNotFoundException($"The file {filename} was not found.", filename);
    }

    private protected static IEnumerable<string?[]> MaterializeStringArrays(Func<TDataReader> createReader)
    {
        using var reader = createReader();
        foreach (var values in DataReaderMaterializer.ToStringArrays(reader))
            yield return values;
    }

    private static DbDataReader Adapt(TDataReader reader)
    {
        if (reader is IAsyncDataReader asyncReader)
            return new DbDataReaderAdapter(asyncReader);

        reader.Dispose();
        throw new NotSupportedException($"{typeof(TDataReader).Name} must implement {nameof(IAsyncDataReader)} to be exposed as a DbDataReader.");
    }
}
