using System.Text;
using Packata.DataPackage;
using Packata.DataPackage.Serialization;
using PocketCsvReader.Frictionless;

namespace PocketCsvReader.Csvy;

/// <summary>Opens a CSVY resource and exposes its metadata and streaming CSV data.</summary>
public sealed class CsvyReader : IDisposable
{
    private CsvyReader(Resource metadata, CsvDataReader dataReader)
        => (Metadata, DataReader) = (metadata, dataReader);

    public Resource Metadata { get; }
    public CsvDataReader DataReader { get; }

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
        var text = new StreamReader(stream, encoding ?? Encoding.UTF8, true, 4096, leaveOpen);
        try
        {
            var (yaml, lineTerminator) = ReadFrontMatter(text);
            using var descriptor = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
            var resource = new DataPackageFactory().LoadResourceFromStream(descriptor, SerializationFormat.Yaml);
            resource.Dialect ??= new TableDelimitedDialect { LineTerminator = lineTerminator };
            var profile = FrictionlessProfile.Create(resource);
            if (!string.IsNullOrEmpty(resource.Compression))
                throw new NotSupportedException("An embedded CSVY payload cannot declare separate compression.");
            // Only empty physical lines between the front matter and payload are ignored.
            // Peek leaves the first character of the actual CSV record in the same buffered reader.
            while (text.Peek() is '\r' or '\n')
                text.Read();
            return new CsvyReader(resource, new PayloadReader(profile).Open(text));
        }
        catch
        {
            text.Dispose();
            throw;
        }
    }

    private static (string Yaml, string LineTerminator) ReadFrontMatter(TextReader reader)
    {
        var (opening, lineTerminator) = ReadOpeningLine(reader);
        var first = opening.TrimEnd();
        if (!first.EndsWith("---", StringComparison.Ordinal))
            throw new InvalidDataException("CSVY must begin with a YAML front matter marker.");
        var prefix = first[..^3];
        if (prefix.Any(char.IsLetterOrDigit))
            throw new InvalidDataException("Invalid CSVY front matter marker.");

        var buffer = new StringBuilder();
        while (reader.ReadLine() is { } line)
        {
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

    private static (string Line, string Terminator) ReadOpeningLine(TextReader reader)
    {
        var line = new StringBuilder();
        var character = reader.Read();
        while (character >= 0 && character is not ('\r' or '\n'))
        {
            line.Append((char)character);
            character = reader.Read();
        }
        if (character < 0)
            throw new InvalidDataException("CSVY must begin with a YAML front matter marker.");
        var terminator = character == '\n' ? "\n" : "\r";
        if (character == '\r' && reader.Peek() == '\n')
        {
            reader.Read();
            terminator = "\r\n";
        }
        return (line.ToString(), terminator);
    }

    public CsvDataReader ToDataReader() => DataReader;
    public void Dispose() => DataReader.Dispose();

    private sealed class PayloadReader(CsvProfile profile) : CsvReader(profile)
    {
        public CsvDataReader Open(TextReader reader) => CreateDataReader(reader, false);
    }
}
