using System.Reflection;

namespace PocketCsvReader.SecurityLogs;

public abstract class SecurityLogReader : FlatFileReader<SecurityLogProfile, SecurityLogDataReader>
{
    protected SecurityLogReader(SecurityLogProfile profile)
        : base(profile)
    { }

    protected override int StreamBufferSize => Profile.ParserOptimizations.BufferSize;

    internal override IEnumerable<string?>? SeekConfiguration => this is CefReader or LeefReader && Profile.Attributes is { } attributes
        ? ["security-log", Profile.Format.ToString(), Profile.ParserOptimizations.HandleSpecialValues.ToString(),
            Profile.ParserOptimizations.UnescapeChars.ToString(), .. attributes]
        : null;

    protected override SecurityLogDataReader CreateDataReader(Stream stream)
        => new(stream, Profile);

    protected override bool SupportsDecodedInput => true;

    protected override SecurityLogDataReader CreateDataReader(TextReader reader, bool leaveOpen)
        => new(reader, Profile, leaveOpen);

    public IEnumerable<T> To<T>(string filename, Func<SecurityLogDataReader, T>? mapper = null)
        => ReadObjects(OpenRead(filename), mapper);

    public IEnumerable<T> To<T>(Stream stream, Func<SecurityLogDataReader, T>? mapper = null)
        => ReadObjects(stream, mapper);

    public IEnumerable<T> To<T>(ReaderSource source, Func<SecurityLogDataReader, T>? mapper = null)
    {
        ConstructorInfo? constructor = null;
        return MapSourceRows(source, mapper ??
            (record => InvokeConstructor<T>(constructor ??= ResolveConstructor<T>(record.FieldCount), record)));
    }

    public IEnumerable<T> To<T>(Func<SecurityLogDataReader, T>? mapper = null) => To(BoundSource, mapper);

    private IEnumerable<T> ReadObjects<T>(Stream stream, Func<SecurityLogDataReader, T>? mapper)
    {
        using var reader = ToDataReader(stream);
        ConstructorInfo? constructor = null;
        while (reader.Read())
        {
            constructor ??= mapper is null ? ResolveConstructor<T>(reader.FieldCount) : null;
            yield return mapper is not null ? mapper(reader) : InvokeConstructor<T>(constructor!, reader);
        }
    }

    private static ConstructorInfo ResolveConstructor<T>(int fieldCount)
        => typeof(T).GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(candidate => candidate.GetParameters().Length == fieldCount)
            ?? throw new InvalidOperationException($"Type '{typeof(T).Name}' must expose one public constructor with {fieldCount} parameters.");

    private static T InvokeConstructor<T>(ConstructorInfo constructor, SecurityLogDataReader reader)
    {
        var parameters = constructor.GetParameters();
        var values = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            values[i] = GetTypedValue(reader, i, parameters[i].ParameterType);
        return (T)constructor.Invoke(values);
    }

    private static object? GetTypedValue(SecurityLogDataReader reader, int ordinal, Type type)
    {
        var method = typeof(SecurityLogReader)
            .GetMethod(nameof(GetTypedValueCore), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(type);
        try
        {
            return method.Invoke(null, [reader, ordinal]);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }

    private static T GetTypedValueCore<T>(SecurityLogDataReader reader, int ordinal)
        => reader.GetFieldValue<T>(ordinal);
}

