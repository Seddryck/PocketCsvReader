using System.Data.Common;
using System.Text;
using Packata.DataPackage;
using Packata.DataPackage.Serialization;
using PocketCsvReader.Frictionless;

namespace PocketCsvReader.Csvy;

/// <summary>Opens a CSVY resource and exposes its metadata and streaming CSV data.</summary>
public sealed class CsvyReader : ReaderWithSource, IRowReader, IDisposable, IAsyncDisposable
{
    private readonly Encoding? _encoding;
    private readonly Resource? _metadata;
    private readonly CsvDataReader? _dataReader;

    public CsvyReader(ReaderSource? source = null, Encoding? encoding = null)
    {
        _encoding = encoding;
        if (source is not null)
            SetSource(source);
    }

    private CsvyReader(Resource metadata, CsvDataReader dataReader)
        => (_metadata, _dataReader) = (metadata, dataReader);

    public Resource Metadata => _metadata ?? throw new InvalidOperationException("Open a CSVY input to access its metadata.");
    public CsvDataReader DataReader => _dataReader ?? throw new InvalidOperationException("Open a CSVY input to access its cursor.");

    public static CsvyReader Open(string path, Encoding? encoding = null)
    {
        var stream = File.OpenRead(path);
        try
        {
            return Open(stream, encoding);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads the YAML front matter and retains the same decoded reader for the payload.</summary>
    public static CsvyReader Open(Stream stream, Encoding? encoding = null, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return OpenCore(new StreamReader(stream, encoding ?? Encoding.UTF8, true, 4096, leaveOpen), false, false, default)
            .GetAwaiter().GetResult();
    }

    /// <summary>Opens a single source and exposes its YAML metadata and CSV cursor.</summary>
    public static CsvyReader Open(ReaderSource source, Encoding? encoding = null)
        => OpenSingle(source, encoding, false, default).GetAwaiter().GetResult();

    /// <summary>Asynchronously reads the YAML front matter from a file and opens its CSV payload.</summary>
    public static ValueTask<CsvyReader> OpenAsync(string path, Encoding? encoding = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return OpenAsync(stream, encoding, false, cancellationToken);
    }

    /// <summary>Asynchronously reads the YAML front matter and retains the decoded input for the CSV payload.</summary>
    public static ValueTask<CsvyReader> OpenAsync(Stream stream, Encoding? encoding = null, bool leaveOpen = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return OpenCore(new StreamReader(stream, encoding ?? Encoding.UTF8, true, 4096, leaveOpen), false, true, cancellationToken);
    }

    public static ValueTask<CsvyReader> OpenAsync(ReaderSource source, Encoding? encoding = null,
        CancellationToken cancellationToken = default)
        => OpenSingle(source, encoding, true, cancellationToken);

    private static ValueTask<CsvyReader> OpenSingle(ReaderSource source, Encoding? encoding, bool asynchronous, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        var input = source.GetSingle(nameof(CsvyReader), allowsText: true, asynchronous);
        return input.OpenText is { } openText ? OpenCore(openText(), input.LeaveTextOpen, asynchronous, token)
            : ReaderSourceOperations.UseBytes(input, nameof(CsvyReader), asynchronous, seekable: false, token,
                stream => OpenCore(new StreamReader(stream, encoding ?? Encoding.UTF8, true, 4096), false, asynchronous, token));
    }

    private static async ValueTask<CsvyReader> OpenCore(TextReader input, bool leaveOpen, bool asynchronous, CancellationToken token)
    {
        var text = new FrontMatterInput(input, leaveOpen);
        try
        {
            token.ThrowIfCancellationRequested();
            var (yaml, lineTerminator) = await ReadFrontMatter(text, asynchronous, token).ConfigureAwait(false);
            using var descriptor = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
            var resource = new DataPackageFactory().LoadResourceFromStream(descriptor, SerializationFormat.Yaml);
            resource.Dialect ??= new TableDelimitedDialect { LineTerminator = lineTerminator };
            var profile = FrictionlessProfile.Create(resource);
            if (!string.IsNullOrEmpty(resource.Compression))
                throw new NotSupportedException("An embedded CSVY payload cannot declare separate compression.");
            await text.SkipEmptyLines(asynchronous, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return new CsvyReader(resource, new PayloadReader(profile).Open(text));
        }
        catch
        {
            text.Dispose();
            throw;
        }
    }

    private static async ValueTask<(string Yaml, string LineTerminator)> ReadFrontMatter(FrontMatterInput reader,
        bool asynchronous, CancellationToken token)
    {
        var (opening, lineTerminator) = await reader.ReadHeaderLine(asynchronous, token).ConfigureAwait(false);
        if (opening is null || lineTerminator is null)
            throw new InvalidDataException("CSVY must begin with a YAML front matter marker.");
        var first = opening.TrimEnd();
        if (!first.EndsWith("---", StringComparison.Ordinal))
            throw new InvalidDataException("CSVY must begin with a YAML front matter marker.");
        var prefix = first[..^3];
        if (prefix.Any(char.IsLetterOrDigit))
            throw new InvalidDataException("Invalid CSVY front matter marker.");

        var buffer = new StringBuilder();
        while ((await reader.ReadHeaderLine(asynchronous, token).ConfigureAwait(false)).Line is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.TrimEnd() == first)
                return (buffer.Length == 0 ? "{}" : buffer.ToString(), lineTerminator);
            if (prefix.Length > 0 && line == prefix.TrimEnd())
            {
                buffer.AppendLine();
                continue;
            }
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("Inconsistent CSVY front matter comment prefix.");
            buffer.AppendLine(line[prefix.Length..]);
        }
        throw new InvalidDataException("CSVY YAML front matter has no closing marker.");
    }

    public IAsyncDataReader ToDataReader(ReaderSource source)
        => ReaderSourceOperations.CreateBatch(source, nameof(CsvyReader), allowsText: true,
            (input, stream, asynchronous, token) => OpenPayload(input, stream, _encoding, asynchronous, token));

    public CsvDataReader ToDataReader() => _dataReader ?? Open(BoundSource, _encoding).DataReader;

    public DbDataReader ToDbDataReader(ReaderSource source) => new DbDataReaderAdapter(ToDataReader(source));
    public DbDataReader ToDbDataReader() => _dataReader is null ? ToDbDataReader(BoundSource) : new DbDataReaderAdapter(DataReader);

    public ValueTask<DbDataReader> ToDbDataReaderAsync(ReaderSource source, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(ToDbDataReader(source));
    }

    public ValueTask<DbDataReader> ToDbDataReaderAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(ToDbDataReader());
    }

    public IEnumerable<T> To<T>(ReaderSource source, Func<CsvDataReader, T>? mapper = null)
        => RowReaderExtensions.MapRows(this, source, AdaptMapper(mapper));

    public IEnumerable<T> To<T>(Func<CsvDataReader, T>? mapper = null)
        => _dataReader is null ? To(BoundSource, mapper) : RowReaderExtensions.MapRows(ToDbDataReader, AdaptMapper(mapper));

    public IEnumerable<T> To<T>(string filename, Func<CsvDataReader, T>? mapper = null)
        => To(ReaderSource.File(filename), mapper);

    public IEnumerable<T> To<T>(Stream stream, Func<CsvDataReader, T>? mapper = null, bool leaveOpen = false)
        => To(ReaderSource.From(stream, leaveOpen), mapper);

    public IAsyncEnumerable<T> ToAsync<T>(ReaderSource source, Func<CsvDataReader, T>? mapper = null, CancellationToken cancellationToken = default)
        => RowReaderExtensions.MapRowsAsync(this, source, AdaptMapper(mapper), cancellationToken);

    public IAsyncEnumerable<T> ToAsync<T>(Func<CsvDataReader, T>? mapper = null, CancellationToken cancellationToken = default)
        => _dataReader is null ? ToAsync(BoundSource, mapper, cancellationToken)
            : RowReaderExtensions.MapRowsAsync(_ => new(ToDbDataReader()), AdaptMapper(mapper), cancellationToken);

    public IAsyncEnumerable<T> ToAsync<T>(string filename, Func<CsvDataReader, T>? mapper = null, CancellationToken cancellationToken = default)
        => ToAsync(ReaderSource.File(filename), mapper, cancellationToken);

    public IAsyncEnumerable<T> ToAsync<T>(Stream stream, Func<CsvDataReader, T>? mapper = null, bool leaveOpen = false,
        CancellationToken cancellationToken = default)
        => ToAsync(ReaderSource.From(stream, leaveOpen), mapper, cancellationToken);

    private static async ValueTask<IAsyncDataReader> OpenPayload(ReaderSource.Input input, Stream? stream, Encoding? encoding,
        bool asynchronous, CancellationToken token)
    {
        var opened = input.OpenText is { } openText
            ? await OpenCore(openText(), input.LeaveTextOpen, asynchronous, token).ConfigureAwait(false)
            : await OpenCore(new StreamReader(stream ?? throw new InvalidOperationException("The CSVY source did not provide a stream."),
                encoding ?? Encoding.UTF8, true, 4096), false, asynchronous, token).ConfigureAwait(false);
        return opened.DataReader;
    }

    private static Func<DbDataReader, T> AdaptMapper<T>(Func<CsvDataReader, T>? mapper)
        => mapper is null ? RowConstructor<T>.Map : rows => mapper(CurrentCsvReader((DbDataReaderAdapter)rows));

    private static CsvDataReader CurrentCsvReader(DbDataReaderAdapter rows)
        => (CsvDataReader)(rows.InnerReader is FlatFileBatchDataReader batch ? batch.Current : rows.InnerReader);

    public void Dispose() => _dataReader?.Dispose();
    public ValueTask DisposeAsync() => _dataReader?.DisposeAsync() ?? ValueTask.CompletedTask;

    private sealed class PayloadReader(CsvProfile profile) : CsvReader(profile)
    {
        public CsvDataReader Open(TextReader reader) => CreateDataReader(reader, false);
    }
}
