using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace PocketCsvReader;

internal static class RowConstructor<T>
{
    private static readonly ConcurrentDictionary<int, Mapping> Mappings = new();

    internal static ConstructorInfo Resolve(int fieldCount)
        => typeof(T).GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(constructor => constructor.GetParameters().Length == fieldCount)
            ?? throw new InvalidOperationException($"Type '{typeof(T).Name}' must expose one public constructor with {fieldCount} parameters.");

    internal static T Map(DbDataReader record)
    {
        var mapping = Mappings.GetOrAdd(record.FieldCount, Create);
        var values = new object?[mapping.Getters.Length];
        for (int ordinal = 0; ordinal < values.Length; ordinal++)
            values[ordinal] = mapping.Getters[ordinal](record, ordinal);

        try
        {
            return (T)mapping.Constructor.Invoke(values);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } cause)
        {
            ExceptionDispatchInfo.Throw(cause);
            throw;
        }
    }

    private static Mapping Create(int fieldCount)
    {
        var constructor = Resolve(fieldCount);
        var read = typeof(RowConstructor<T>).GetMethod(nameof(Read), BindingFlags.Static | BindingFlags.NonPublic)!;
        var getters = Array.ConvertAll(constructor.GetParameters(), parameter =>
            read.MakeGenericMethod(parameter.ParameterType).CreateDelegate<Func<DbDataReader, int, object?>>());
        return new(constructor, getters);
    }

    private static object? Read<TField>(DbDataReader record, int ordinal)
    {
        if (!record.IsDBNull(ordinal))
            return record.GetFieldValue<TField>(ordinal);
        return default(TField) is null ? null
            : throw new InvalidCastException($"Column {ordinal} is null and cannot be mapped to {typeof(TField).Name}.");
    }

    private sealed record Mapping(ConstructorInfo Constructor, Func<DbDataReader, int, object?>[] Getters);
}
