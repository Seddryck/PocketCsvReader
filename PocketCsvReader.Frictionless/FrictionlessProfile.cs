using Packata.Core;
using Packata.DataPackage;
using PocketCsvReader.Configuration;

namespace PocketCsvReader.Frictionless;

/// <summary>Converts native Frictionless descriptors into configuration for CSV parsing.</summary>
public static class FrictionlessProfile
{
    public static CsvProfile Create(Resource resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return new CsvProfile(
            MapDialect(resource.Dialect ?? new TableDelimitedDialect()),
            resource.Schema is null ? null : MapSchema(resource.Schema),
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
    {
        ArgumentNullException.ThrowIfNull(schema);
        ISchemaDescriptorBuilder builder = schema.FieldsMatch == FieldsMatching.Exact
            ? new SchemaDescriptorBuilder().Indexed()
            : new SchemaDescriptorBuilder().Named();
        foreach (var field in schema.Fields)
            AddField(builder, schema, field);
        return builder.Build();
    }

    private static void AddField(ISchemaDescriptorBuilder builder, Schema schema, Field field)
    {
        var name = field.Name ?? throw new ArgumentException("A schema field must have a name.");
        var logicalType = field.Type ?? (field switch
        {
            NumberField => "number",
            IntegerField => "integer",
            BooleanField => "boolean",
            DateField => "date",
            TimeField => "time",
            DateTimeField => "datetime",
            YearField => "year",
            YearMonthField => "yearmonth",
            ObjectField => "object",
            ArrayField => "array",
            GeoPointField => "geopoint",
            GeoJsonField => "geojson",
            DurationField => "duration",
            AnyField => "any",
            _ => "string"
        });
        var type = new RuntimeTypeMapper().Map(logicalType, field.Format);
        if (type == typeof(object))
        {
            if (logicalType is "any" or "object" or "array" or "geopoint" or "geojson" or "duration")
                type = typeof(string);
            else
                throw new NotSupportedException($"Unsupported Frictionless field type '{logicalType}'.");
        }

        FieldDescriptorBuilder Configure(FieldDescriptorBuilder fieldBuilder)
        {
            fieldBuilder.WithDataSourceTypeName(logicalType);
            var missing = field.MissingValues ?? schema.MissingValues;
            if (missing is not null)
            {
                foreach (var value in missing)
                    fieldBuilder.WithSequence(value.Value, null);
            }
            if (field is BooleanField boolean)
            {
                fieldBuilder.WithParser(input => boolean.TrueValues.Contains(input) ? true
                    : boolean.FalseValues.Contains(input) ? false
                    : throw new FormatException($"Invalid boolean value for '{name}'."));
            }
            return fieldBuilder;
        }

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
            case TemporalField when type == typeof(DateOnly) || type == typeof(TimeOnly) ||
                type == typeof(DateTime) || type == typeof(DateTimeOffset):
                var format = field.Format;
                if (string.IsNullOrEmpty(format) || format == "default")
                    new DefaultFormatMapper().TryGetMapping(logicalType, out format);
                if (string.IsNullOrEmpty(format) || format == "any")
                {
                    builder.WithField(type, name, Configure);
                }
                else
                {
                    builder.WithTemporalField(type, name, b =>
                    {
                        Configure(b);
                        return b.WithFormat(DateTimeFormatConverter.Convert(format));
                    });
                }
                break;
            default:
                builder.WithField(type, name, Configure);
                break;
        }
    }
}
