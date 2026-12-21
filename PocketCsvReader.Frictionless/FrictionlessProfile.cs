using Packata.Core;
using Packata.DataPackage;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Frictionless;

/// <summary>Converts native Frictionless descriptors into configuration for CSV parsing.</summary>
public static class FrictionlessProfile
{
    private static readonly IReadOnlyDictionary<Type, string> LogicalTypes = new Dictionary<Type, string>
    {
        [typeof(NumberField)] = "number",
        [typeof(IntegerField)] = "integer",
        [typeof(BooleanField)] = "boolean",
        [typeof(DateField)] = "date",
        [typeof(TimeField)] = "time",
        [typeof(DateTimeField)] = "datetime",
        [typeof(YearField)] = "year",
        [typeof(YearMonthField)] = "yearmonth",
        [typeof(ObjectField)] = "object",
        [typeof(ArrayField)] = "array",
        [typeof(GeoPointField)] = "geopoint",
        [typeof(GeoJsonField)] = "geojson",
        [typeof(DurationField)] = "duration",
        [typeof(AnyField)] = "any",
        [typeof(StringField)] = "string"
    };

    public static CsvProfile Create(Resource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var dialect = MapDialect(resource.Dialect ?? new TableDelimitedDialect());
        return new CsvProfile(
            dialect,
            resource.Schema is null ? null : MapSchema(resource.Schema, matchByOrdinal: !dialect.Header),
            new ResourceDescriptorBuilder().WithEncoding(resource.Encoding)
                .WithCompression(resource.Compression).Build());
    }

    public static DialectDescriptor MapDialect(TableDialect dialect)
    {
        ArgumentNullException.ThrowIfNull(dialect);
        if (dialect is TableSpreadsheetDialect or TableDatabaseDialect or TableStructuredDialect)
            throw new NotSupportedException("The resource must use a delimited table dialect.");

        var builder = new DialectDescriptorBuilder()
            .WithDelimiter(Character(dialect.Delimiter, "delimiter") ?? throw new ArgumentException("A delimiter is required."))
            .WithLineTerminator(dialect.LineTerminator)
            .WithQuoteChar(Character(dialect.QuoteChar, "quoteChar"))
            .WithDoubleQuote(dialect.DoubleQuote)
            .WithEscapeChar(Character(dialect.EscapeChar, "escapeChar"))
            .WithCommentChar(Character(dialect.CommentChar, "commentChar"))
            .WithCommentRows(dialect.CommentRows?.ToArray() ?? [])
            .WithNullSequence(dialect.NullSequence)
            .WithSkipInitialSpace(dialect.SkipInitialSpace)
            .WithHeader(dialect.Header)
            .WithHeaderRepeat(dialect is not TableDelimitedDialect delimited || delimited.HeaderRepeat)
            .WithHeaderJoin(dialect.HeaderJoin ?? " ");
        if (dialect.Header && dialect.HeaderRows is not null)
            builder.WithHeaderRows(dialect.HeaderRows.ToArray());
        return builder.Build();
    }

    private static char? Character(string? value, string name)
    {
        if (string.IsNullOrEmpty(value))
            return null;
        if (value.Length != 1)
            throw new NotSupportedException($"The CSV {name} must be a single character.");
        return value[0];
    }

    public static SchemaDescriptor? MapSchema(Schema schema)
        => MapSchema(schema, matchByOrdinal: false);

    private static SchemaDescriptor? MapSchema(Schema schema, bool matchByOrdinal)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ISchemaDescriptorBuilder builder = matchByOrdinal || schema.FieldsMatch == FieldsMatching.Exact
            ? new SchemaDescriptorBuilder().Indexed()
            : new SchemaDescriptorBuilder().Named();
        foreach (var field in schema.Fields)
            AddField(builder, schema, field);
        return builder.Build();
    }

    private static void AddField(ISchemaDescriptorBuilder builder, Schema schema, Field field)
    {
        var name = field.Name ?? throw new ArgumentException("A schema field must have a name.");
        var logicalType = ResolveLogicalType(field);
        var type = ResolveRuntimeType(logicalType, field.Format);

        FieldDescriptorBuilder Configure(FieldDescriptorBuilder fieldBuilder)
            => ConfigureField(fieldBuilder, schema, field, logicalType, name);

        if (field is NumericField { BareNumber: false })
            throw new NotSupportedException($"Non-bare numbers are unsupported for '{name}'.");

        switch (field)
        {
            case NumberField number:
                builder.WithNumberField(type, name, b =>
                {
                    Configure(b);
                    return b.WithFormat(f => f.WithGroupChar(number.GroupChar?.ToString() ?? string.Empty)
                        .WithDecimalChar(number.DecimalChar ?? '.'));
                });
                break;
            case IntegerField integer:
                builder.WithIntegerField(type, name, b =>
                {
                    Configure(b);
                    return b.WithFormat(f => f.WithGroupChar(integer.GroupChar?.ToString() ?? string.Empty));
                });
                break;
            case TemporalField when IsTemporalType(type):
                AddTemporalField(builder, field, name, logicalType, type, Configure);
                break;
            default:
                builder.WithField(type, name, Configure);
                break;
        }
    }

    private static string ResolveLogicalType(Field field)
    {
        if (field.Type is not null)
            return field.Type;
        // Native model types can also be constructed programmatically without a Type value.
        for (var type = field.GetType(); type is not null; type = type.BaseType)
        {
            if (LogicalTypes.TryGetValue(type, out var logicalType))
                return logicalType;
        }
        return "string";
    }

    private static Type ResolveRuntimeType(string logicalType, string? format)
    {
        var type = new RuntimeTypeMapper().Map(logicalType, format);
        if (type != typeof(object))
            return type;
        if (logicalType is "any" or "object" or "array" or "geopoint" or "geojson" or "duration")
            return typeof(string);
        throw new NotSupportedException($"Unsupported Frictionless field type '{logicalType}'.");
    }

    private static FieldDescriptorBuilder ConfigureField(
        FieldDescriptorBuilder builder, Schema schema, Field field, string logicalType, string name)
    {
        builder.WithDataSourceTypeName(logicalType);
        var missing = field.MissingValues ?? schema.MissingValues;
        if (missing is not null)
        {
            foreach (var value in missing)
                builder.WithSequence(value.Value, null);
        }
        if (field is BooleanField boolean)
        {
            builder.WithParser(input => boolean.TrueValues.Contains(input) ? true
                : boolean.FalseValues.Contains(input) ? false
                : throw new FormatException($"Invalid boolean value for '{name}'."));
        }
        return builder;
    }

    private static bool IsTemporalType(Type type)
        => type == typeof(DateOnly) || type == typeof(TimeOnly) ||
           type == typeof(DateTime) || type == typeof(DateTimeOffset);

    private static void AddTemporalField(
        ISchemaDescriptorBuilder builder, Field field, string name, string logicalType,
        Type type, Func<FieldDescriptorBuilder, FieldDescriptorBuilder> configure)
    {
        var format = field.Format;
        if (string.IsNullOrEmpty(format) || format == "default")
            new DefaultFormatMapper().TryGetMapping(logicalType, out format);
        if (string.IsNullOrEmpty(format) || format == "any")
        {
            builder.WithField(type, name, configure);
            return;
        }
        builder.WithTemporalField(type, name, b =>
        {
            configure(b);
            return b.WithFormat(DateTimeFormatConverter.Convert(format));
        });
    }
}
