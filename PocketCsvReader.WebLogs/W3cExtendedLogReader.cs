namespace PocketCsvReader.WebLogs;

public sealed class W3cExtendedLogReader : WebLogReader
{
    public W3cExtendedLogReader()
        : this(new WebLogProfile(WebLogFormat.W3cExtended))
    { }

    public W3cExtendedLogReader(WebLogProfile profile)
        : base(EnsureFormat(profile))
    { }

    /// <summary>Reads the declared column layout from the first #Fields directive.</summary>
    public SchemaResult ReadSchema(string filename)
    {
        using var reader = ToDataReader(filename);
        return reader.ReadDeclaredSchema();
    }

    /// <summary>Reads the declared column layout and takes ownership of the input stream.</summary>
    public SchemaResult ReadSchema(Stream stream)
    {
        using var reader = ToDataReader(stream);
        return reader.ReadDeclaredSchema();
    }

    public SchemaResult ReadSchema(ReaderSource source)
    {
        using var reader = (WebLogDataReader)OpenSource(source, useAsync: false, default).GetAwaiter().GetResult();
        return reader.ReadDeclaredSchema();
    }

    public SchemaResult ReadSchema() => ReadSchema(BoundSource);

    private static WebLogProfile EnsureFormat(WebLogProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.Format == WebLogFormat.W3cExtended
            ? profile
            : throw new ArgumentException("A W3C Extended Log Format profile is required.", nameof(profile));
    }
}
